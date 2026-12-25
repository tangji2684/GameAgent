using System.Diagnostics;
using GameAgent.Core.Execution;
using GameAgent.Core.Memory;
using GameAgent.Core.Models;
using GameAgent.Core.Planning;
using GameAgent.Core.Providers;

namespace GameAgent.App.Services;

public sealed record FramePreview(byte[] Jpeg, long Sequence, long TimestampMs, double CaptureMs);

public sealed record PlanExecution(
    int PlanId,
    DateTimeOffset Time,
    int Turn,
    ThinkingTier Tier,
    AgentMode Mode,
    string ActionsSummary,
    int Steps,
    int DurationMs,
    bool IsObserveOnly,
    int ThinkingBudgetTokens);

/// <summary>
/// 单个会话的调度核心（每个“进程 + 模型”组合一个实例）：
/// - 采集线程：按 ObserveHz 抓取 720p JPEG，写入 24 秒帧缓冲、推送预览、唤醒规划线程；
/// - 规划线程：仅在需要下一段动作时调用模型（同一时刻最多一个请求）；动态思考模式附带 6 帧记忆拼图，
///   按 ThinkingBudgetPolicy 的档位分配 token；解析成功后把计划立即装载或排队；
/// - 执行线程：按 ActionHz 推进 ActionPlanExecutor 并通过 InputInjector 注入；同时监控焦点，
///   游戏不在前台时立即自动暂停并释放按键；预取下一计划的时间点由推理延迟 EWMA 决定。
/// 逻辑时钟在暂停期间停止，因此短暂暂停不会冲掉 24 秒画面与 5 分钟思考记忆。
/// </summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    private sealed record QueuedPlan(ActionPlan Plan, int Turn, AgentMode Mode, ThinkingTier Tier, int ThinkingBudgetTokens);

    /// <summary>可关闭的异步闸门：暂停时关闭，恢复时打开。</summary>
    private sealed class AsyncGate
    {
        private readonly object _lock = new();
        private TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _open;

        public bool IsOpen { get { lock (_lock) return _open; } }

        public void Open()
        {
            TaskCompletionSource<bool>? toRelease = null;
            lock (_lock)
            {
                if (_open) return;
                _open = true;
                toRelease = _tcs;
            }
            toRelease.TrySetResult(true);
        }

        public void Close()
        {
            lock (_lock)
            {
                if (!_open) return;
                _open = false;
                _tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public Task WaitAsync(CancellationToken ct)
        {
            Task task;
            lock (_lock)
            {
                if (_open) return Task.CompletedTask;
                task = _tcs.Task;
            }
            return task.WaitAsync(ct);
        }
    }

    private readonly IModelClient _client;
    private readonly GameProcessInfo _process;
    private readonly string _modelId;
    private readonly InputInjector _injector = new();
    private readonly ScreenFrameCapturer _capturer = new();
    private readonly FrameRingBuffer _frames = new(24_000, 240);
    private readonly ThoughtJournal _journal = new(15 * 60 * 1000, 400, 30_000, 5 * 60 * 1000);
    private readonly ThinkingBudgetPolicy _policy = new();
    private readonly ActionPlanExecutor _executor = new();
    private readonly SessionClock _clock = new(startRunning: false);
    private readonly CoalescingSignal _brainWake = new();
    private readonly AsyncGate _gate = new();

    private readonly object _stateGate = new();
    private readonly object _executionGate = new();
    private readonly Dictionary<string, long> _noticeTicks = new();

    private AgentSettings _settings;
    private AgentRunState _state = AgentRunState.Idle;
    private Task[]? _loopTasks;
    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _inferCts;
    private QueuedPlan? _queuedPlan;
    private bool _forceReplan = true;
    private int _requestVersion;
    private readonly List<UserNote> _pendingNotes = new();
    private string? _lastParseError;
    private double _latencyEwmaMs;
    private double _lastInferenceMs;
    private int _consecutiveRequestErrors;
    private long _frameSequence;
    private long _frameCount;
    private int _planCounter;
    private volatile bool _disposed;

    public AgentRunState State { get { lock (_stateGate) return _state; } }
    public GameProcessInfo Process => _process;
    public string ModelId => _modelId;

    public event Action<FramePreview>? PreviewReady;
    public event Action<ThoughtRecord>? ThoughtReady;
    public event Action<AgentNotice>? Notice;
    public event Action<PlanExecution>? PlanStarted;
    public event Action<ContextUsage>? ContextUsageChanged;
    public event Action<AgentRunState, bool, string?>? StateChanged;

    public AgentRuntime(IModelClient client, AgentSettings settings, GameProcessInfo process, string modelId)
    {
        _client = client;
        _settings = settings.Clone().Normalize();
        _process = process;
        _modelId = modelId;
    }

    // ==================================================================== 对外控制

    /// <summary>开始或继续：先把游戏窗口激活到前台，验证焦点后再打开闸门。</summary>
    public async Task<bool> StartOrResumeAsync()
    {
        if (_disposed) return false;
        if (State == AgentRunState.Running) return true;

        if (!InputInjector.TryActivateWindow(_process.Handle))
        {
            // 某些系统/窗口的前台切换在 SetForegroundWindow 之后还会延迟生效：这里再宽限一小段时间并重试，
            // 避免游戏其实已经切到前台却被误判为失败。
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(60);
                if (_disposed) return false;
                if (InputInjector.IsGameWindowForeground(_process.Handle)) break;
                if (i is 3 or 7 && InputInjector.TryActivateWindow(_process.Handle)) break;
            }
        }
        if (_disposed) return false;
        if (!InputInjector.IsGameWindowForeground(_process.Handle))
        {
            RaiseNoticeNow(NoticeLevel.Warning, Localization.T("无法将游戏窗口切换到前台，已取消本次开始。请确认游戏窗口没有最小化，然后重试。"));
            return false;
        }

        // 给窗口切换与首帧渲染留一点时间，再确认一次焦点。
        await Task.Delay(90).ConfigureAwait(false);
        if (_disposed) return false;
        if (!InputInjector.IsGameWindowForeground(_process.Handle))
        {
            RaiseNoticeNow(NoticeLevel.Warning, Localization.T("游戏窗口没有保持在前台，已取消本次开始。请先点击游戏窗口再回到 GameAgent 点击「开始」。"));
            return false;
        }

        var startLoops = false;
        lock (_stateGate)
        {
            if (_disposed) return false;
            if (_state == AgentRunState.Running) return true;
            _clock.Resume();
            _state = AgentRunState.Running;
            _forceReplan = true;
            _queuedPlan = null;
            _requestVersion++;
            CancelInferenceLocked();
            if (_loopTasks == null)
            {
                _loopCts = new CancellationTokenSource();
                var ct = _loopCts.Token;
                _loopTasks = new Task[]
                {
                    Task.Run(() => CaptureLoopAsync(ct)),
                    Task.Run(() => BrainLoopAsync(ct)),
                    Task.Run(() => ActionLoopAsync(ct))
                };
                startLoops = true;
            }
        }

        _gate.Open();
        _brainWake.Signal();
        RaiseState(AgentRunState.Running, false, null);

        if (startLoops)
        {
            // 让未观察到的循环级异常也能被记录（循环内部已各自兜底）。
            _ = Task.WhenAll(_loopTasks!).ContinueWith(t =>
            {
                if (t.IsFaulted) RaiseNotice(NoticeLevel.Error, Localization.T("后台循环异常退出：") + t.Exception?.GetBaseException().Message);
            }, TaskScheduler.Default);
        }
        return true;
    }

    /// <summary>手动暂停（用户点击暂停按钮或快捷键）。</summary>
    public void Pause() => PauseInternal(automatic: false, reason: null);

    /// <summary>运行中向模型追加一条补充指令（可带图片）：取消在途请求、中止当前动作并立即用最新画面重新规划；暂停时则排队到下次请求。</summary>
    public void SendUserNote(UserNote note)
    {
        if (_disposed || note == null || note.IsEmpty) return;
        var cleaned = new UserNote((note.Text ?? string.Empty).Trim(), note.ImageDataUrls);

        lock (_stateGate)
        {
            _pendingNotes.Add(cleaned);
            _forceReplan = true;
            _queuedPlan = null;
            _requestVersion++;
            CancelInferenceLocked();
        }

        if (State == AgentRunState.Running)
        {
            lock (_executionGate)
            {
                var releases = _executor.Abort();
                _injector.TryInject(releases);
            }
        }
        _brainWake.Signal();
    }

    /// <summary>在线更新设置（频率、模式、提示词、上下文预算、温度等）。模式切换会安全中止旧模式的动作并立即重新规划。</summary>
    public void UpdateSettings(AgentSettings newSettings)
    {
        if (_disposed) return;
        var normalized = newSettings.Clone().Normalize();
        var modeChanged = false;

        lock (_stateGate)
        {
            modeChanged = normalized.Mode != _settings.Mode;
            Volatile.Write(ref _settings, normalized);
            if (!modeChanged) return;

            _queuedPlan = null;
            _forceReplan = true;
            _requestVersion++;
            _policy.Reset(normalized.Mode);
            CancelInferenceLocked();
        }

        if (State == AgentRunState.Running)
        {
            lock (_executionGate)
            {
                var releases = _executor.Abort();
                _injector.TryInject(releases);
            }
        }
        _brainWake.Signal();
    }

    /// <summary>清空 24 秒画面、思考记忆、预算状态与待发指令；仅允许在非运行状态调用。</summary>
    public void ResetMemory()
    {
        if (_disposed || State == AgentRunState.Running) return;
        lock (_stateGate)
        {
            _frames.Clear();
            _journal.Clear();
            _policy.Reset(_settings.Mode);
            _queuedPlan = null;
            _forceReplan = true;
            _requestVersion++;
            _lastParseError = null;
            _latencyEwmaMs = 0;
            _lastInferenceMs = 0;
            _consecutiveRequestErrors = 0;
            _pendingNotes.Clear();
            CancelInferenceLocked();
        }
        RaiseContext(ContextUsage.Empty(_settings.ContextLengthK * 1024));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_executionGate)
        {
            lock (_stateGate)
            {
                _state = AgentRunState.Paused;
                _clock.Pause();
                _forceReplan = true;
                _requestVersion++;
                CancelInferenceLocked();
            }
            _injector.TryInject(_executor.Abort());
        }
        _gate.Close();

        CancellationTokenSource? cts;
        Task[]? tasks;
        lock (_stateGate)
        {
            cts = _loopCts;
            tasks = _loopTasks;
            _loopCts = null;
            _loopTasks = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* ignored */ }
        }
        if (tasks != null)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // 超时或已取消均继续清理。
            }
        }

        lock (_executionGate)
        {
            _injector.TryInject(_executor.Abort());
        }
        cts?.Dispose();
        _injector.Dispose();
        _capturer.Dispose();
        _brainWake.Dispose();
    }

    // ==================================================================== 采集线程

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await WaitGateAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                var settings = Volatile.Read(ref _settings);
                var observeHz = Math.Clamp(settings.ObserveHz, AgentSettings.MinObserveHz, AgentSettings.MaxObserveHz);
                var intervalMs = 1000.0 / observeHz;
                var startedTick = Stopwatch.GetTimestamp();

                if (!NativeMethods.IsWindow(_process.Handle))
                {
                    PauseInternal(automatic: true, reason: Localization.T("游戏窗口已关闭，已自动暂停。"));
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    continue;
                }
                if (NativeMethods.IsIconic(_process.Handle))
                {
                    RaisePeriodicNotice("capture-minimized", NoticeLevel.Warning, Localization.T("游戏窗口已最小化，暂时无法采集画面。恢复窗口后会继续。"));
                    await Task.Delay((int)Math.Max(100, intervalMs), ct).ConfigureAwait(false);
                    continue;
                }

                byte[]? jpeg = null;
                double captureMs = 0;
                try
                {
                    var sw = Stopwatch.StartNew();
                    jpeg = _capturer.CaptureJpeg(_process.Handle);
                    sw.Stop();
                    captureMs = sw.Elapsed.TotalMilliseconds;
                }
                catch (CaptureException ex)
                {
                    RaisePeriodicNotice("capture-error", NoticeLevel.Error, ex.Message);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RaisePeriodicNotice("capture-error", NoticeLevel.Error, Localization.T("画面捕获失败：") + ex.Message);
                }

                if (jpeg != null && _gate.IsOpen && State == AgentRunState.Running)
                {
                    var timestamp = _clock.NowMs;
                    var sequence = Interlocked.Increment(ref _frameSequence);
                    var frame = new FrameRecord(sequence, timestamp, jpeg);
                    _frames.Add(frame);
                    Interlocked.Increment(ref _frameCount);
                    RaisePreview(new FramePreview(jpeg, sequence, timestamp, captureMs));
                    _brainWake.Signal();

                    if (sequence == 1)
                    {
                        RaiseNotice(NoticeLevel.Success, Localization.F("开始观察「{0}」，以 {1:0.#} Hz 读取 1280×720 画面。", _process.ProcessName, observeHz));
                    }
                }

                var elapsedMs = (Stopwatch.GetTimestamp() - startedTick) * 1000.0 / Stopwatch.Frequency;
                var remaining = intervalMs - elapsedMs;
                if (remaining > 1) await Task.Delay((int)Math.Min(remaining, 10_000), ct).ConfigureAwait(false);
                else await Task.Yield();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            PauseInternal(automatic: true, reason: Localization.T("画面采集线程异常，已自动暂停：") + ex.Message);
        }
    }

    // ==================================================================== 规划线程

    private async Task BrainLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await WaitGateAsync(ct).ConfigureAwait(false);
                await _brainWake.WaitAsync(ct).ConfigureAwait(false);

                // 一次唤醒只尝试一轮请求；完成/失败后回到外层等待下一次唤醒（帧、用户指令、模式切换、恢复）。
                while (!ct.IsCancellationRequested && _gate.IsOpen)
                {
                    AgentSettings? snapshot = null;
                    ThinkingDecision? decision = null;
                    CancellationTokenSource? inferCts = null;
                    List<UserNote>? notesSnapshot = null;
                    string? lastError = null;
                    var nowMs = 0L;
                    var version = 0;
                    var needPlan = false;

                    lock (_executionGate)
                    {
                        lock (_stateGate)
                        {
                            if (_state == AgentRunState.Running
                                && (_forceReplan || (_queuedPlan == null && NeedsPlanLocked(_clock.NowMs))))
                            {
                                _forceReplan = false;
                                snapshot = Volatile.Read(ref _settings);
                                nowMs = _clock.NowMs;
                                version = _requestVersion;
                                decision = _policy.BeginTurn(nowMs, snapshot.Mode, _latencyEwmaMs);
                                notesSnapshot = _pendingNotes.ToList();
                                lastError = _lastParseError;
                                inferCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                var old = _inferCts;
                                _inferCts = inferCts;
                                old?.Cancel();
                                needPlan = true;
                            }
                        }
                    }

                    if (!needPlan || inferCts == null || decision == null || snapshot == null || notesSnapshot == null)
                        break;

                    var requestCt = inferCts.Token;
                    try
                    {
                        // ---- 1) 取同一快照里的当前画面与 24 秒采样，并合成记忆拼图（仅动态思考）
                        var frames = _frames.CaptureSnapshot(6, 24_000);
                        if (frames.Latest == null)
                        {
                            // 还没有画面：稍候等下一帧。
                            break;
                        }

                        byte[]? sheet = null;
                        if (decision.Mode == AgentMode.Adaptive && frames.Samples.Count > 0)
                        {
                            try
                            {
                                sheet = ImageComposer.ComposeMemorySheet(frames.Samples);
                            }
                            catch
                            {
                                sheet = null; // 拼图失败时退化为仅当前画面，不阻塞行动。
                            }
                        }

                        // ---- 2) 组装提示词（含预算裁剪），并先以估计值刷新上下文圆环
                        var prompt = PromptBuilder.Build(new PromptBuildRequest
                        {
                            Settings = snapshot,
                            Advice = decision,
                            CurrentFrame = frames.Latest,
                            MemorySheetJpeg = sheet,
                            SheetSamples = frames.Samples,
                            Journal = _journal,
                            PendingNotes = notesSnapshot,
                            LastError = lastError,
                            NowMs = nowMs
                        });
                        RaiseContext(prompt.Usage);

                        // ---- 3) 调用模型（同一个会话同一时刻最多一个在途请求）
                        var temperature = decision.Mode == AgentMode.Instant
                            ? Math.Min(snapshot.Temperature, 0.2)
                            : snapshot.Temperature;
                        var chatRequest = new ChatRequest(
                            _modelId,
                            prompt.Messages,
                            decision.MaxTokens,
                            Math.Clamp(temperature, 0.0, 1.0),
                            TopP: 0.9,
                            Mode: decision.Mode,
                            Tier: decision.Tier,
                            ThinkingBudgetTokens: decision.ThinkingBudgetTokens,
                            AllowReasoning: decision.Mode == AgentMode.Adaptive);
                        var result = await _client.ChatAsync(ProviderConfig.FromSettings(snapshot), chatRequest, requestCt).ConfigureAwait(false);

                        // 服务端返回真实 prompt_tokens 时，优先用真实值刷新圆环。
                        if (result.PromptTokens > 0)
                        {
                            RaiseContext(prompt.Usage with { UsedTokens = result.PromptTokens, IsEstimated = false });
                        }

                        // ---- 4) 解析计划
                        var parsed = ActionPlanParser.Parse(result.Content, result.ReasoningContent, decision.Mode);
                        var responseTime = _clock.NowMs;
                        var latency = result.LatencyMs;
                        var plan = parsed.Plan;
                        var parseError = parsed.Error;
                        if (!parsed.Success && string.Equals(result.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
                            parseError += Localization.T("（finish_reason=length，输出可能被截断）");

                        var record = new ThoughtRecord(
                            TimeMs: responseTime,
                            Turn: decision.Turn,
                            Mode: decision.Mode,
                            Tier: decision.Tier,
                            Think: decision.Mode == AgentMode.Instant ? string.Empty : (plan?.Think ?? parsed.Think),
                            Memory: plan?.Memory ?? string.Empty,
                            Confidence: plan?.Confidence ?? 0,
                            ActionsSummary: ActionSummaryFormatter.Format(plan),
                            ParseOk: parsed.Success,
                            ParseError: parseError,
                            LatencyMs: latency,
                            RawSnippet: parsed.Success ? null : BuildFailureSnippet(parsed, result),
                            ThinkingBudgetTokens: decision.ThinkingBudgetTokens);

                        if (!parsed.Success || plan == null)
                        {
                            lock (_stateGate)
                            {
                                if (_state != AgentRunState.Running || version != _requestVersion) break;
                                _policy.RecordParseFailure();
                                _lastParseError = parseError;
                            }

                            RaiseThought(record);
                            // 解析失败：不消耗待发指令，短暂退避后用最新画面自动重试（预算已升级为“深度”）。
                            await Task.Delay(decision.Mode == AgentMode.Instant ? 70 : 140, requestCt).ConfigureAwait(false);
                            _brainWake.Signal();
                            break;
                        }

                        // ---- 5) 在锁内验收并放置计划。若期间发生暂停、新指令或模式切换，版本已变化，直接丢弃陈旧响应。
                        var accepted = false;
                        var loadedNow = false;
                        PlanExecution? startedNow = null;

                        lock (_executionGate)
                        {
                            lock (_stateGate)
                            {
                                if (_state == AgentRunState.Running && version == _requestVersion)
                                {
                                    accepted = true;

                                    if (notesSnapshot.Count > 0)
                                    {
                                        var remove = Math.Min(notesSnapshot.Count, _pendingNotes.Count);
                                        _pendingNotes.RemoveRange(0, remove);
                                    }

                                    _policy.RecordSuccess(plan.Confidence);
                                    _lastParseError = null;
                                    _consecutiveRequestErrors = 0;
                                    _lastInferenceMs = latency;
                                    _latencyEwmaMs = _latencyEwmaMs <= 0 ? latency : _latencyEwmaMs * 0.7 + latency * 0.3;

                                    if (decision.Mode == AgentMode.Adaptive)
                                        _journal.Add(record, responseTime);

                                    if (_executor.IsActive)
                                    {
                                        _queuedPlan = new QueuedPlan(plan, decision.Turn, decision.Mode, decision.Tier, decision.ThinkingBudgetTokens);
                                    }
                                    else
                                    {
                                        _executor.LoadPlan(plan, _clock.NowMs);
                                        loadedNow = true;
                                        startedNow = CreatePlanExecution(plan, decision.Turn, decision.Mode, decision.Tier, decision.ThinkingBudgetTokens);
                                    }
                                }
                            }
                        }

                        if (!accepted) break;

                        RaiseThought(record);
                        if (loadedNow && startedNow != null) RaisePlanStarted(startedNow);
                        break;
                    }
                    catch (OperationCanceledException) when (requestCt.IsCancellationRequested)
                    {
                        // 暂停 / 新指令 / 模式切换 / 退出导致取消：后续由闸门、挂起的唤醒信号或退出令牌接管。
                        break;
                    }
                    catch (ModelClientException ex)
                    {
                        var stale = false;
                        lock (_stateGate) stale = _state != AgentRunState.Running || version != _requestVersion;
                        if (stale) break;

                        int errors;
                        lock (_stateGate)
                        {
                            _consecutiveRequestErrors++;
                            errors = _consecutiveRequestErrors;
                        }
                        RaiseNotice(NoticeLevel.Error, Localization.T("模型请求失败：") + ex.Message);

                        if (IsFatalModelError(ex) || errors >= 3)
                        {
                            PauseInternal(automatic: true, reason: IsFatalModelError(ex)
                                ? Localization.T("模型服务配置、鉴权或模型名异常，已自动暂停：") + ex.Message
                                : Localization.T("模型连续 3 次请求失败，已自动暂停：") + ex.Message);
                            break;
                        }

                        var backoff = Math.Min(2500, 400 * (1 << Math.Min(errors - 1, 3)));
                        await Task.Delay(backoff, ct).ConfigureAwait(false);
                        lock (_stateGate)
                        {
                            if (_state == AgentRunState.Running && version == _requestVersion) _forceReplan = true;
                        }
                        _brainWake.Signal();
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        RaiseNotice(NoticeLevel.Error, Localization.T("模型请求被意外取消，将在稍后重试。"));
                        try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                        lock (_stateGate)
                        {
                            if (_state == AgentRunState.Running && version == _requestVersion) _forceReplan = true;
                        }
                        _brainWake.Signal();
                        break;
                    }
                    catch (Exception ex)
                    {
                        RaiseNotice(NoticeLevel.Error, Localization.T("规划流程异常：") + ex.Message);
                        var stale = false;
                        lock (_stateGate) stale = _state != AgentRunState.Running || version != _requestVersion;
                        if (stale) break;
                        try { await Task.Delay(600, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                        lock (_stateGate)
                        {
                            if (_state == AgentRunState.Running && version == _requestVersion) _forceReplan = true;
                        }
                        _brainWake.Signal();
                        break;
                    }
                    finally
                    {
                        lock (_stateGate)
                        {
                            if (ReferenceEquals(_inferCts, inferCts)) _inferCts = null;
                        }
                        inferCts.Dispose();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            PauseInternal(automatic: true, reason: Localization.T("规划线程异常，已自动暂停：") + ex.Message);
        }
    }

    /// <summary>在持有执行锁与状态锁时调用：判断当前是否该为下一段动作发起规划（预取）。</summary>
    private bool NeedsPlanLocked(long nowMs)
    {
        if (!_executor.IsActive) return true;
        var total = _executor.TotalDurationMs;
        if (total <= 0) return true;

        // 预取提前量 ≈ 1.2 × 推理耗时 EWMA，最多占计划时长的 72%，同时保证 5 Hz 帧节拍至少命中一次。
        var predicted = _latencyEwmaMs > 0 ? _latencyEwmaMs * 1.2 : 160;
        predicted = Math.Clamp(predicted, 100, 950);
        if (_settings.Mode == AgentMode.Instant) predicted = Math.Min(predicted, 450);
        var lookahead = Math.Min(predicted, total * 0.72);
        return _executor.RemainingMs(nowMs) <= lookahead;
    }

    private PlanExecution CreatePlanExecution(ActionPlan plan, int turn, AgentMode mode, ThinkingTier tier, int budget)
    {
        var id = Interlocked.Increment(ref _planCounter);
        return new PlanExecution(
            id,
            DateTimeOffset.Now,
            turn,
            tier,
            mode,
            ActionSummaryFormatter.Format(plan),
            plan.Steps.Count,
            plan.DurationMs,
            plan.IsObserveOnly,
            budget);
    }

    // ==================================================================== 执行线程

    private async Task ActionLoopAsync(CancellationToken ct)
    {
        NativeMethods.TimeBeginPeriod(1);
        try
        {
            var nextTick = 0L;
            while (!ct.IsCancellationRequested)
            {
                await WaitGateAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                if (!_gate.IsOpen || State != AgentRunState.Running)
                {
                    nextTick = 0;
                    continue;
                }

                // 30 Hz 焦点守卫：游戏一旦不在前台，立即暂停并释放按键；绝不向其他窗口注入任何事件。
                if (!InputInjector.IsGameWindowForeground(_process.Handle))
                {
                    PauseInternal(automatic: true, reason: Localization.T("游戏窗口失去焦点，已自动暂停并释放按键。点击「继续」或发送指令可恢复。"));
                    continue;
                }

                var settings = Volatile.Read(ref _settings);
                var actionHz = Math.Clamp(settings.ActionHz, AgentSettings.MinActionHz, AgentSettings.MaxActionHz);
                var period = Stopwatch.Frequency / (double)actionHz;
                var nowTick = Stopwatch.GetTimestamp();
                if (nextTick == 0 || nowTick - nextTick > period * 3 || nowTick < nextTick) nextTick = nowTick;

                var nowMs = _clock.NowMs;
                PlanExecution? startedPlan = null;
                var signalBrain = false;
                var needPause = false;
                string? pauseReason = null;

                lock (_executionGate)
                {
                    if (_state != AgentRunState.Running) continue;

                    var events = new List<InputEvent>(20);
                    try
                    {
                        // 1) 推进当前计划（可能在本拍完成并发出自动释放）
                        if (_executor.IsActive)
                        {
                            var tick = _executor.Tick(nowMs);
                            if (tick.Events.Count > 0) events.AddRange(tick.Events);
                        }

                        // 2) 若执行器空闲而队列里有下一计划，立即装载并在同一拍执行其第一步，实现无缝衔接
                        if (!_executor.IsActive && TryTakeQueuedPlanLocked(out var queued))
                        {
                            var releases = _executor.LoadPlan(queued.Plan, nowMs);
                            if (releases.Count > 0) events.AddRange(releases);
                            startedPlan = CreatePlanExecution(queued.Plan, queued.Turn, queued.Mode, queued.Tier, queued.ThinkingBudgetTokens);
                            signalBrain = true;

                            var first = _executor.Tick(nowMs);
                            if (first.Events.Count > 0) events.AddRange(first.Events);
                        }

                        // 3) 注入前再次确认焦点；任何事件都绝不发给非游戏窗口
                        if (events.Count > 0)
                        {
                            if (!InputInjector.IsGameWindowForeground(_process.Handle))
                            {
                                needPause = true;
                                pauseReason = Localization.T("游戏窗口失去焦点，已自动暂停并释放按键。点击「继续」或发送指令可恢复。");
                            }
                            else
                            {
                                _injector.Inject(events);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is InputInjectionException or ObjectDisposedException or InvalidOperationException)
                    {
                        needPause = true;
                        pauseReason = ex.Message;
                    }
                    catch (Exception ex)
                    {
                        needPause = true;
                        pauseReason = Localization.T("动作执行异常：") + ex.Message;
                    }
                }

                if (needPause)
                {
                    PauseInternal(automatic: true, reason: pauseReason ?? Localization.T("键鼠注入失败，已自动暂停。"));
                    continue;
                }

                if (startedPlan != null) RaisePlanStarted(startedPlan);
                if (signalBrain) _brainWake.Signal();

                // 按绝对节拍对齐下一次 Tick；落后过多时重新对齐，避免补拍风暴。
                nextTick += (long)period;
                var waitTicks = nextTick - Stopwatch.GetTimestamp();
                if (waitTicks > 0)
                {
                    var waitMs = waitTicks * 1000.0 / Stopwatch.Frequency;
                    if (waitMs >= 1.6) await Task.Delay((int)Math.Floor(waitMs - 1.0), ct).ConfigureAwait(false);
                    else await Task.Yield();
                }
                else
                {
                    if (Stopwatch.GetTimestamp() - nextTick > period * 2)
                        nextTick = Stopwatch.GetTimestamp();
                    await Task.Yield();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            PauseInternal(automatic: true, reason: Localization.T("动作线程异常，已自动暂停：") + ex.Message);
        }
        finally
        {
            NativeMethods.TimeEndPeriod(1);
        }
    }

    private bool TryTakeQueuedPlanLocked(out QueuedPlan plan)
    {
        lock (_stateGate)
        {
            if (_queuedPlan != null && _state == AgentRunState.Running)
            {
                plan = _queuedPlan;
                _queuedPlan = null;
                return true;
            }
        }
        plan = null!;
        return false;
    }

    // ==================================================================== 暂停 / 唤醒辅助

    private void PauseInternal(bool automatic, string? reason)
    {
        if (_disposed) return;
        var changed = false;
        lock (_executionGate)
        {
            lock (_stateGate)
            {
                if (_state != AgentRunState.Running) return;
                _state = AgentRunState.Paused;
                _clock.Pause();
                _queuedPlan = null;
                _forceReplan = true;
                _requestVersion++;
                CancelInferenceLocked();
                changed = true;
            }

            // 在同一个执行锁内中止计划并释放所有按下的键与鼠标键，保证不会与 30 Hz 注入并发。
            _injector.TryInject(_executor.Abort());
        }

        _gate.Close();
        if (changed) RaiseState(AgentRunState.Paused, automatic, reason);
    }

    private void CancelInferenceLocked()
    {
        try
        {
            _inferCts?.Cancel();
        }
        catch
        {
            // ignored
        }
    }

    private async Task WaitGateAsync(CancellationToken ct)
    {
        while (true)
        {
            if (!_gate.IsOpen) await _gate.WaitAsync(ct).ConfigureAwait(false);
            if (_gate.IsOpen) return;
        }
    }

    private static bool IsFatalModelError(ModelClientException ex) =>
        ex.StatusCode is 400 or 401 or 403 or 404
        || ex.Message.Contains("附加请求参数", StringComparison.Ordinal)
        || ex.Message.Contains("Extra request body", StringComparison.Ordinal);

    private static string BuildFailureSnippet(PlanParseResult parsed, ChatResult result)
    {
        var text = !string.IsNullOrWhiteSpace(parsed.CleanedContent)
            ? parsed.CleanedContent
            : parsed.Reasoning;
        if (string.IsNullOrWhiteSpace(text)) text = result.ReasoningContent;
        if (string.IsNullOrWhiteSpace(text)) text = Localization.T("(空响应)");
        text = text.Trim().Replace("\r\n", "\n");
        return text.Length <= 360 ? text : text[..360] + "…";
    }

    // ==================================================================== 事件投递（订阅者异常不影响后台线程）

    private void RaisePreview(FramePreview preview) => SafeInvoke(PreviewReady, preview);
    private void RaiseThought(ThoughtRecord record) => SafeInvoke(ThoughtReady, record);
    private void RaiseNotice(AgentNotice notice) => SafeInvoke(Notice, notice);
    private void RaisePlanStarted(PlanExecution plan) => SafeInvoke(PlanStarted, plan);
    private void RaiseContext(ContextUsage usage) => SafeInvoke(ContextUsageChanged, usage);

    private void RaiseState(AgentRunState state, bool automatic, string? reason)
    {
        try
        {
            StateChanged?.Invoke(state, automatic, reason);
        }
        catch
        {
            // ignored
        }
    }

    private static void SafeInvoke<T>(Action<T>? handler, T arg)
    {
        if (handler == null) return;
        try
        {
            handler(arg);
        }
        catch
        {
            // 界面订阅者异常不应杀死采集/规划/执行线程。
        }
    }

    private void RaiseNotice(NoticeLevel level, string message, string? detail = null)
    {
        var notice = new AgentNotice(_clock.NowMs, level, message, detail);
        SafeInvoke(Notice, notice);
    }

    private void RaiseNoticeNow(NoticeLevel level, string message)
    {
        var notice = new AgentNotice(_clock.NowMs, level, message);
        SafeInvoke(Notice, notice);
    }

    private void RaisePeriodicNotice(string key, NoticeLevel level, string message)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_noticeTicks)
        {
            if (_noticeTicks.TryGetValue(key, out var last)
                && (now - last) * 1000.0 / Stopwatch.Frequency < 2500)
                return;
            _noticeTicks[key] = now;
        }
        RaiseNotice(level, message);
    }
}
