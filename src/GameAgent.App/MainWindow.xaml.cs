using System.Globalization;
using System.Text;
using GameAgent.App.Services;
using GameAgent.Core.Memory;
using GameAgent.Core.Models;
using GameAgent.Core.Providers;
using GameAgent.Core.Settings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Storage.Streams;
using VirtualKey = Windows.System.VirtualKey;
using Windows.UI;
using IOPath = System.IO.Path;
using Colors = Microsoft.UI.Colors;

namespace GameAgent.App;

public sealed partial class MainWindow : Window
{
    private const string DefaultOllamaUrl = "http://127.0.0.1:11434";
    private const string DefaultOpenAiUrl = "http://127.0.0.1:8000/v1";

    private static readonly SolidColorBrush WhiteBrush = new(Colors.White);
    private static readonly SolidColorBrush PreviewDarkBrush = new(Color.FromArgb(255, 11, 11, 13));
    private static readonly SolidColorBrush AmberTextBrush = new(Color.FromArgb(255, 154, 91, 0));

    private readonly ModelClient _client = new();
    private readonly string _settingsPath;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _toastTimer;
    private AgentSettings _settings;

    private AgentRuntime? _runtime;
    private ContextUsage? _lastUsage;
    private GameProcessInfo? _selectedProcess;
    private IReadOnlyList<GameProcessInfo> _processes = Array.Empty<GameProcessInfo>();
    private bool _processesLoading;
    private string? _processesError;

    private List<ModelInfo> _availableModels = new();
    private bool _modelsLoading;
    private string? _modelsError;
    private string? _loadedModel;
    private string? _loadingModel;
    private bool _loadingInProgress;
    private bool _unloadingInProgress;
    private CancellationTokenSource? _modelOpCts;

    private AgentRunState _runState = AgentRunState.Idle;
    private bool _pauseWasAutomatic;
    private bool _starting;
    private bool _suppressUiEvents;
    private bool _isClosing;
    private bool _autoScrollLog = true;
    private int _turnCount;
    private readonly List<UserNote> _pendingDraftNotes = new();
    private readonly List<ComposerAttachment> _composerAttachments = new();
    private const int MaxComposerAttachments = 4;

    private sealed class ComposerAttachment
    {
        public required string DataUrl { get; init; }
        public required BitmapImage Thumbnail { get; init; }
        public required string Name { get; init; }
    }

    private bool _previewBusy;
    private FramePreview? _pendingPreview;

    private ModelProvider _settingsDraftProvider = ModelProvider.Ollama;

    public MainWindow()
    {
        InitializeComponent();

        _settingsPath = IOPath.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameAgent", "settings.json");
        _settings = SettingsStore.Load(_settingsPath);
        // 在构建任何界面文案之前先应用上次选择的界面语言（空值默认中文）。
        Localization.SetLanguage(_settings.UiLanguage, notify: false);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveSettingsSafe();
        };
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.6) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Toast.Visibility = Visibility.Collapsed;
        };

        ConfigureWindow();

        if (SettingsFlyout != null) SettingsFlyout.Opening += (_, _) => PopulateSettingsFlyout();

        // 兜底：部分 WinUI 3 桌面场景下 Flyout 点击外部不会自动收起。这里监听根元素的按下与 Esc，
        // 点击不在所属按钮范围内的任意位置就收起浮层；点击所属按钮仍交给 Flyout 自身的开关逻辑。
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), true);
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnRootKeyDown), true);

        InitializeUiFromSettings();
        ApplyLanguage();

        Closed += OnWindowClosed;
        Activated += OnWindowActivated;
        _ = RunSafeAsync(async () =>
        {
            await RefreshProcessesAsync(selectFromSettings: true);
            await RefreshModelsAsync(announce: false);
        });
    }

    private void ConfigureWindow()
    {
        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);
            // 默认 1480×940；屏幕较小时按工作区缩小并居中，避免窗口超出屏幕。
            var work = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary).WorkArea;
            var width = Math.Clamp(1480, 1024, Math.Max(1024, work.Width - 32));
            var height = Math.Clamp(940, 640, Math.Max(640, work.Height - 32));
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                work.X + (work.Width - width) / 2,
                work.Y + (work.Height - height) / 2,
                width,
                height));

            var titleBar = appWindow.TitleBar;
            if (titleBar != null)
            {
                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
                titleBar.ButtonForegroundColor = Color.FromArgb(255, 29, 29, 31);
                titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 161, 161, 166);
                titleBar.ButtonHoverBackgroundColor = Color.FromArgb(18, 0, 0, 0);
                titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 29, 29, 31);
                titleBar.ButtonPressedBackgroundColor = Color.FromArgb(32, 0, 0, 0);
                titleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 29, 29, 31);
            }
        }
        catch
        {
            // 自定义标题栏在极老版本 Windows 上可能不可用；界面其余部分仍可正常使用。
        }
    }

    // ==================================================================== 初始化与状态刷新

    private void InitializeUiFromSettings()
    {
        _suppressUiEvents = true;
        try
        {
            PromptBox.Text = _settings.GamePrompt;
            PromptCountText.Text = Localization.F("{0} 字", PromptBox.Text.Length);
            ObserveHzBox.Text = FormatHz(_settings.ObserveHz);
            ActionHzBox.Text = _settings.ActionHz.ToString(CultureInfo.InvariantCulture);
            ContextSlider.Value = _settings.ContextLengthK;
            ContextBubbleText.Text = $"{_settings.ContextLengthK}K";
            ModeSegmentGrid.UpdateLayout();
        }
        finally
        {
            _suppressUiEvents = false;
        }

        _runState = AgentRunState.Idle;
        UpdateFrequencyHints();
        UpdateModeUi();
        UpdateContextUi(null);
        UpdateProcessUi();
        UpdateModelUi();
        UpdateRunUi();
    }

    private void UpdateHeaderStatus()
    {
        if (HeaderStatusText == null) return;
        if (_loadingInProgress)
        {
            HeaderStatusText.Text = Localization.T("正在加载模型…");
            HeaderStatusDot.Fill = ResBrush("AccentAmberBrush");
            return;
        }
        if (_unloadingInProgress)
        {
            HeaderStatusText.Text = Localization.T("正在卸载模型…");
            HeaderStatusDot.Fill = ResBrush("AccentAmberBrush");
            return;
        }

        switch (_runState)
        {
            case AgentRunState.Running:
                HeaderStatusText.Text = Localization.T("运行中");
                HeaderStatusDot.Fill = ResBrush("AccentGreenBrush");
                break;
            case AgentRunState.Paused:
                HeaderStatusText.Text = _pauseWasAutomatic ? Localization.T("已自动暂停") : Localization.T("已暂停");
                HeaderStatusDot.Fill = ResBrush("AccentAmberBrush");
                break;
            default:
                if (!string.IsNullOrEmpty(_loadedModel))
                {
                    HeaderStatusText.Text = Localization.T("模型已就绪");
                    HeaderStatusDot.Fill = ResBrush("AccentGreenBrush");
                }
                else
                {
                    HeaderStatusText.Text = Localization.T("待机");
                    HeaderStatusDot.Fill = ResBrush("InkQuaternaryBrush");
                }
                break;
        }
    }

    private void UpdateRunUi()
    {
        if (StartButton == null) return;

        var running = _runState == AgentRunState.Running;
        var paused = _runState == AgentRunState.Paused;
        var hasImage = PreviewImage.Source != null;

        StartButton.IsEnabled = !running && !_starting;
        StartButtonText.Text = running ? Localization.T("运行中") : paused ? Localization.T("继续") : Localization.T("开始");
        PauseButton.IsEnabled = running && !_starting;
        ClearMemoryButton.IsEnabled = !running;

        PausedOverlay.Visibility = paused && hasImage ? Visibility.Visible : Visibility.Collapsed;
        if (paused)
        {
            PausedTitle.Text = _pauseWasAutomatic ? Localization.T("已自动暂停") : Localization.T("已暂停");
            PausedSubtitle.Text = _pauseWasAutomatic
                ? Localization.T("键鼠已释放；发送指令或点击「继续」可恢复")
                : Localization.T("键鼠已全部释放，画面采集已停止");
            PreviewLiveText.Text = Localization.T("已暂停");
        }
        else if (running)
        {
            PreviewLiveText.Text = hasImage ? Localization.T("实时") : Localization.T("观察中");
        }
        else
        {
            PreviewLiveText.Text = hasImage ? Localization.T("预览") : Localization.T("待机");
        }
        PreviewLiveDot.Fill = running
            ? ResBrush("AccentGreenBrush")
            : paused ? ResBrush("AccentAmberBrush") : ResBrush("InkQuaternaryBrush");

        if (!hasImage)
        {
            PausedOverlay.Visibility = Visibility.Collapsed;
            PreviewCaptionChip.Visibility = Visibility.Collapsed;
            PreviewEmptyPanel.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewEmptyPanel.Visibility = Visibility.Collapsed;
        }

        UpdatePreviewEmptyText();
        UpdateHeaderStatus();
        UpdateSendButtonState();
    }

    private void UpdateSendButtonState()
    {
        if (SendButton == null) return;
        var hasContent = !string.IsNullOrWhiteSpace(ComposerBox.Text) || _composerAttachments.Count > 0;
        SendButton.IsEnabled = hasContent;
        SendArrow.Stroke = hasContent ? WhiteBrush : ResBrush("DisabledInkBrush");
    }

    private void UpdatePreviewEmptyText()
    {
        if (PreviewEmptyTitle == null) return;
        if (_selectedProcess == null)
        {
            PreviewEmptyTitle.Text = Localization.T("选择游戏窗口后开始观察");
            PreviewEmptySubtitle.Text = Localization.F("画面会以 1280×720 · {0} Hz 送入模型", FormatHz(_settings.ObserveHz));
        }
        else
        {
            PreviewEmptyTitle.Text = _loadedModel == null ? Localization.T("窗口已就绪，等待加载模型") : Localization.T("已就绪，点击「开始」进入游戏");
            PreviewEmptySubtitle.Text = Localization.F("{0} · 画面以 1280×720 · {1} Hz 送入模型", _selectedProcess.ProcessName, FormatHz(_settings.ObserveHz));
        }
    }

    private void UpdateFrequencyHints()
    {
        if (ObserveHintText == null) return;
        var obs = _settings.ObserveHz;
        var frameEvery = obs > 0 ? 1000.0 / obs : 0;
        ObserveHintText.Text = Localization.F("0.5–10 Hz · 每 {0:0.#} 毫秒读取一帧 1280×720 画面", frameEvery);
        var act = _settings.ActionHz;
        ActionHintText.Text = Localization.F("5–60 Hz · 每 {0:0.#} 毫秒执行一拍键鼠动作", 1000.0 / Math.Max(1, act));
        PreviewRateText.Text = $"{FormatHz(obs)} Hz";
        UpdatePreviewEmptyText();
    }

    private void UpdateModeUi()
    {
        if (AdaptiveModeButton == null) return;
        var adaptive = _settings.Mode == AgentMode.Adaptive;

        AdaptiveModeButton.Foreground = adaptive ? WhiteBrush : ResBrush("InkSecondaryBrush");
        InstantModeButton.Foreground = adaptive ? ResBrush("InkSecondaryBrush") : WhiteBrush;
        AdaptiveModeButton.Opacity = adaptive ? 1.0 : 0.72;
        InstantModeButton.Opacity = adaptive ? 0.72 : 1.0;

        ModeDescriptionText.Text = adaptive
            ? Localization.T("先思考再行动 · 动态分配思考深度\n附带 24 秒记忆拼图与长程思考，适合探索与解谜")
            : Localization.T("跳过思考 · 直接输出短动作\n只带当前画面，最低延迟，适合反应与操作");
        PreviewModeText.Text = adaptive ? Localization.T("动态思考 · Adaptive") : Localization.T("瞬时动作 · Instant");
        UpdateModeThumbPosition();
    }

    private void UpdateModeThumbPosition()
    {
        if (ModeThumb == null || ModeSegmentGrid == null) return;
        var width = ModeSegmentGrid.ActualWidth;
        if (width <= 0) return;
        var half = width / 2.0;
        ModeThumb.Width = half;
        ModeThumbTransform.X = _settings.Mode == AgentMode.Instant ? half : 0;
    }

    private void UpdateContextUi(ContextUsage? usage)
    {
        if (ContextRingText == null) return;

        if (usage == null || !usage.HasData)
        {
            ContextRingText.Text = "N/A";
            ContextDetailText.Text = "N/A";
            ContextRingArc.Visibility = Visibility.Collapsed;
            ContextRingArc.Stroke = ResBrush("InkBrush");
            ToolTipService.SetToolTip(ContextRingHost, Localization.T("上下文占用：尚无数据（发起模型请求后显示）"));
            return;
        }

        var ratio = usage.Ratio;
        var percent = usage.Percent;
        ContextRingText.Text = $"{percent}%";
        ContextDetailText.Text = $"{FormatTokens(usage.UsedTokens)} / {FormatTokens(usage.ContextWindowTokens)}";

        var stroke = ratio >= 0.90 ? ResBrush("AccentRedBrush")
            : ratio >= 0.75 ? ResBrush("AccentAmberBrush")
            : ResBrush("InkBrush");
        ContextRingArc.Stroke = stroke;
        ContextRingArc.Data = BuildRingGeometry(ratio);
        ContextRingArc.Visibility = ratio > 0 ? Visibility.Visible : Visibility.Collapsed;

        var source = usage.IsEstimated ? Localization.T("估算") : Localization.T("服务端返回");
        ToolTipService.SetToolTip(ContextRingHost,
            Localization.F("上下文占用 {0}%（{1}）\n输入 {2} / 窗口 {3} tokens\n", percent, source, FormatTokens(usage.UsedTokens), FormatTokens(usage.ContextWindowTokens)) +
            Localization.F("系统 {0} · 任务 {1} · 视觉 {2} · 记忆 {3} · 输出预留 {4}", FormatTokens(usage.SystemTokens), FormatTokens(usage.PromptTokens), FormatTokens(usage.VisionTokens), FormatTokens(usage.MemoryTokens), FormatTokens(usage.OutputReserveTokens)));
    }

    /// <summary>生成一个以 12 点钟方向为起点、顺时针扫过 ratio×360° 的圆弧（38×38 坐标空间）。</summary>
    private static Geometry BuildRingGeometry(double ratio)
    {
        const double cx = 19, cy = 19, r = 15.4;
        var sweep = Math.Clamp(ratio, 0, 1) * 360.0;
        var geometry = new PathGeometry();
        if (sweep <= 0) return geometry;

        if (sweep >= 359.5)
        {
            var full = new PathFigure { StartPoint = new Point(cx, cy - r), IsClosed = false, IsFilled = false };
            full.Segments.Add(new ArcSegment { Point = new Point(cx, cy + r), Size = new Size(r, r), IsLargeArc = false, SweepDirection = SweepDirection.Clockwise });
            full.Segments.Add(new ArcSegment { Point = new Point(cx, cy - r), Size = new Size(r, r), IsLargeArc = false, SweepDirection = SweepDirection.Clockwise });
            geometry.Figures.Add(full);
            return geometry;
        }

        sweep = Math.Max(sweep, 9.0); // 极小占比也保留一小段可见弧
        var radians = sweep * Math.PI / 180.0;
        var start = new Point(cx, cy - r);
        var end = new Point(cx + r * Math.Sin(radians), cy - r * Math.Cos(radians));
        var figure = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = end,
            Size = new Size(r, r),
            IsLargeArc = sweep > 180,
            SweepDirection = SweepDirection.Clockwise
        });
        geometry.Figures.Add(figure);
        return geometry;
    }

    private void UpdateModelUi()
    {
        if (ModelPickerText == null) return;

        var selected = _settings.SelectedModel;
        var loadingThis = _loadingInProgress && !string.IsNullOrEmpty(_loadingModel);
        ModelPickerText.Text = loadingThis
            ? Localization.F("正在加载 {0} …", _loadingModel)
            : string.IsNullOrEmpty(selected) ? Localization.T("选择要加载的模型") : selected;
        ModelPickerText.Foreground = loadingThis || !string.IsNullOrEmpty(selected)
            ? ResBrush("InkBrush")
            : ResBrush("InkTertiaryBrush");

        ModelDot.Fill = loadingThis
            ? ResBrush("AccentAmberBrush")
            : !string.IsNullOrEmpty(_loadedModel) && _loadedModel == selected
                ? ResBrush("AccentGreenBrush")
                : ResBrush("InkQuaternaryBrush");

        LoadButtonText.Text = _loadingInProgress ? Localization.T("加载中…") : Localization.T("加载模型");
        LoadModelButton.IsEnabled = !_loadingInProgress && !_unloadingInProgress
                                    && !string.IsNullOrEmpty(selected)
                                    && !string.Equals(_loadedModel, selected, StringComparison.Ordinal);
        UnloadModelButton.IsEnabled = !_loadingInProgress && !_unloadingInProgress && !string.IsNullOrEmpty(_loadedModel);
        ModelPickerButton.IsEnabled = !_loadingInProgress && !_unloadingInProgress;
        SettingsButton.IsEnabled = !_loadingInProgress && !_unloadingInProgress;

        var config = ProviderConfig.FromSettings(_settings);
        var providerName = config.Provider == ModelProvider.Ollama ? Localization.T("Ollama 本地") : Localization.T("OpenAI 兼容");
        if (ModelFlyoutEndpointText != null)
            ModelFlyoutEndpointText.Text = $"{providerName} · {ProviderEndpoints.ChatUrl(config)}";
        if (ModelFlyoutTipText != null)
        {
            ModelFlyoutTipText.Text = config.Provider == ModelProvider.Ollama
                ? Localization.T("提示：先在终端执行 ollama pull qwen2.5vl:7b 等命令拉取视觉模型；加载后会驻留显存约 30 分钟，卸载按钮可立即释放。")
                : Localization.T("提示：OpenAI 兼容服务的「加载」会做一次最小对话校验连通性与模型名；「卸载」只解除本程序的绑定，不会关闭远端模型。");
        }
        ToolTipService.SetToolTip(ModelPickerButton, string.IsNullOrEmpty(_loadedModel)
            ? Localization.T("选择要加载的模型（Ctrl+L）")
            : Localization.F("已加载：{0}（Ctrl+L 更换模型）", _loadedModel));
    }

    private void UpdateModelFlyoutTexts()
    {
        if (ModelFlyoutStatusText == null) return;
        if (_modelsLoading)
        {
            ModelFlyoutStatusText.Text = Localization.T("正在读取模型列表…");
            return;
        }
        if (!string.IsNullOrEmpty(_modelsError))
        {
            ModelFlyoutStatusText.Text = (_settings.ProviderKind == ModelProvider.Ollama
                ? Localization.T("无法连接 Ollama：")
                : Localization.T("无法读取模型列表：")) + _modelsError;
            return;
        }
        ModelFlyoutStatusText.Text = _availableModels.Count == 0
            ? (_settings.ProviderKind == ModelProvider.Ollama
                ? Localization.T("没有发现已安装的模型。请先执行 ollama pull qwen2.5vl:7b 等命令，再点右上角刷新。")
                : Localization.T("服务返回了空模型列表；请确认服务端已加载模型，或检查服务地址。"))
            : Localization.F("发现 {0} 个模型 · 点击选择，再点上方「加载模型」载入", _availableModels.Count);
    }

    private void UpdateProcessUi()
    {
        if (ProcessPickerText == null) return;
        if (_selectedProcess == null)
        {
            ProcessPickerText.Text = Localization.T("选择游戏进程");
            ProcessPickerText.Foreground = ResBrush("InkTertiaryBrush");
            ProcessHintText.Text = Localization.T("未选择窗口");
        }
        else
        {
            ProcessPickerText.Text = $"{_selectedProcess.ProcessName} · {_selectedProcess.WindowTitle}";
            ProcessPickerText.Foreground = ResBrush("InkBrush");
            ProcessHintText.Text = Localization.F("{0}×{1} 客户区 · PID {2}", _selectedProcess.Width, _selectedProcess.Height, _selectedProcess.Pid);
        }
        UpdatePreviewEmptyText();
    }

    // ==================================================================== 设置保存与小工具

    private void ScheduleSave()
    {
        if (_isClosing || _suppressUiEvents) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveSettingsSafe()
    {
        try
        {
            SettingsStore.Save(_settingsPath, _settings);
        }
        catch
        {
            // 保存失败不影响运行；下次修改会再次尝试。
        }
    }

    private async Task RunSafeAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            AddNoticeLog(Localization.T("操作失败：") + ex.Message, NoticeLevel.Error);
            ShowToast(Localization.T("操作失败：") + FirstLine(ex.Message), NoticeLevel.Error);
        }
    }

    private static string FormatHz(double hz) => hz.ToString("0.#", CultureInfo.InvariantCulture);

    private static string FormatTokens(int tokens)
    {
        if (tokens < 1024) return tokens.ToString(CultureInfo.InvariantCulture);
        return (tokens / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + "K";
    }

    private static string FirstLine(string text, int maxChars = 180)
    {
        if (string.IsNullOrWhiteSpace(text)) return Localization.T("未知错误");
        var line = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return line.Length <= maxChars ? line : line[..maxChars] + "…";
    }

    private static T Res<T>(string key) where T : class => (T)Application.Current.Resources[key];
    private static Brush ResBrush(string key) => Res<Brush>(key);
    private static Style ResStyle(string key) => Res<Style>(key);

    private void ShowToast(string message, NoticeLevel level = NoticeLevel.Info)
    {
        if (_isClosing || Toast == null) return;
        ToastText.Text = message;
        ToastDot.Fill = level switch
        {
            NoticeLevel.Success => ResBrush("AccentGreenBrush"),
            NoticeLevel.Warning => ResBrush("AccentAmberBrush"),
            NoticeLevel.Error => ResBrush("AccentRedBrush"),
            _ => ResBrush("InkQuaternaryBrush")
        };
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ==================================================================== 提示词 / 预设

    private void OnPromptTextChanged(object sender, TextChangedEventArgs e)
    {
        if (PromptCountText == null) return;
        var text = PromptBox.Text ?? string.Empty;
        PromptCountText.Text = text.Length == 0 ? Localization.T("0 字（将使用默认提示词）") : Localization.F("{0} 字", text.Length);
        if (_suppressUiEvents) return;
        _settings.GamePrompt = text;
        _runtime?.UpdateSettings(_settings);
        ScheduleSave();
    }

    private void AppendPreset(string snippet)
    {
        var current = PromptBox.Text ?? string.Empty;
        if (current.Contains(snippet, StringComparison.Ordinal))
        {
            ShowToast(Localization.T("这条策略已经在提示词里了。"), NoticeLevel.Info);
            return;
        }
        PromptBox.Text = string.IsNullOrWhiteSpace(current) ? snippet : current.TrimEnd() + "\n\n" + snippet;
        ShowToast(Localization.T("已追加到提示词末尾，不会覆盖你原来的内容。"), NoticeLevel.Success);
    }

    private void OnPresetExploreClick(object sender, RoutedEventArgs e) =>
        AppendPreset("探索解谜策略：优先观察环境中的颜色、光源、图案与可交互物体；遇到机关先停下来分析线索，再小步试探；每次操作后观察场景变化，不要连续重复无效操作。");

    private void OnPresetCombatClick(object sender, RoutedEventArgs e) =>
        AppendPreset("动作战斗策略：先观察或锁定敌人的起手动作，优先闪避并保持血量；攻击后立刻观察敌人反馈与自身硬直，不要贪刀；被包围时先拉开距离，再逐个击破。");

    private void OnPresetDriveClick(object sender, RoutedEventArgs e) =>
        AppendPreset("竞速驾驶策略：沿赛道中心线行驶，入弯前减速、出弯加速；提前观察弯道指示与对手位置，尽量避免碰撞；撞墙后立刻回正方向并重新加速。");

    // ==================================================================== 频率 / 上下文 / 模式

    private void OnNumericBoxGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box) box.SelectAll();
    }

    private void OnFrequencyKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            ApplyFrequenciesFromInputs(showErrors: true);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            ObserveHzBox.Text = FormatHz(_settings.ObserveHz);
            ActionHzBox.Text = _settings.ActionHz.ToString(CultureInfo.InvariantCulture);
            e.Handled = true;
        }
    }

    private void OnFrequencyLostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        ApplyFrequenciesFromInputs(showErrors: false);
    }

    private void SyncFrequencyBoxes()
    {
        if (ObserveHzBox == null) return;
        ObserveHzBox.Text = FormatHz(_settings.ObserveHz);
        ActionHzBox.Text = _settings.ActionHz.ToString(CultureInfo.InvariantCulture);
    }

    private void ApplyFrequenciesFromInputs(bool showErrors)
    {
        if (_suppressUiEvents) return;
        var changed = false;
        var obsText = ObserveHzBox.Text.Trim().Replace('，', '.');
        if (double.TryParse(obsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var obs) && double.IsFinite(obs))
        {
            obs = Math.Clamp(Math.Round(obs * 10) / 10.0, AgentSettings.MinObserveHz, AgentSettings.MaxObserveHz);
            if (Math.Abs(obs - _settings.ObserveHz) > 1e-9)
            {
                _settings.ObserveHz = obs;
                changed = true;
            }
        }
        else if (showErrors)
        {
            ShowToast(Localization.F("观察频率需为 {0}–{1} 之间的数字，已恢复为 {2} Hz。", AgentSettings.MinObserveHz, AgentSettings.MaxObserveHz, FormatHz(_settings.ObserveHz)), NoticeLevel.Warning);
        }

        var actText = ActionHzBox.Text.Trim().Replace('，', '.');
        if (double.TryParse(actText, NumberStyles.Float, CultureInfo.InvariantCulture, out var act) && double.IsFinite(act))
        {
            var clamped = Math.Clamp((int)Math.Round(act, MidpointRounding.AwayFromZero), AgentSettings.MinActionHz, AgentSettings.MaxActionHz);
            if (clamped != _settings.ActionHz)
            {
                _settings.ActionHz = clamped;
                changed = true;
            }
        }
        else if (showErrors)
        {
            ShowToast(Localization.F("键鼠操作频率需为 {0}–{1} 之间的整数，已恢复为 {2} Hz。", AgentSettings.MinActionHz, AgentSettings.MaxActionHz, _settings.ActionHz), NoticeLevel.Warning);
        }

        SyncFrequencyBoxes();
        UpdateFrequencyHints();
        if (!changed) return;

        _runtime?.UpdateSettings(_settings);
        UpdateHeaderStatus();
        ScheduleSave();
    }

    private void OnContextSliderChanged(object? sender, EventArgs e)
    {
        if (ContextSlider == null || ContextBubbleText == null || _suppressUiEvents) return;
        var value = (int)Math.Round(ContextSlider.Value);
        ContextBubbleText.Text = $"{value}K";
        if (value == _settings.ContextLengthK) return;
        _settings.ContextLengthK = value;
        ContextHintText.Text = Localization.F("预算 {0}K · 占满前优先保留任务、关键记忆与最近思考", value);
        _runtime?.UpdateSettings(_settings);

        if (_lastUsage != null)
        {
            // 圆环保留上一轮已用 token，仅把分母换成新的窗口，下一次请求后会被重新估算/真实值覆盖。
            _lastUsage = _lastUsage with { ContextWindowTokens = value * 1024 };
            UpdateContextUi(_lastUsage);
        }
        ScheduleSave();
    }

    private void OnModeSegmentSizeChanged(object sender, SizeChangedEventArgs e) => UpdateModeThumbPosition();

    private async void OnAdaptiveModeClick(object sender, RoutedEventArgs e) => await SetModeAsync(AgentMode.Adaptive);
    private async void OnInstantModeClick(object sender, RoutedEventArgs e) => await SetModeAsync(AgentMode.Instant);

    private Task SetModeAsync(AgentMode mode)
    {
        if (_settings.Mode == mode) return Task.CompletedTask;
        _settings.Mode = mode;
        UpdateModeUi();
        _runtime?.UpdateSettings(_settings);
        ScheduleSave();
        AddNoticeLog(Localization.F("已切换到「{0}」模式，下一轮规划立即生效。", Localization.T(mode.ToDisplayName())), NoticeLevel.Info);
        if (_runState == AgentRunState.Running)
            ShowToast(Localization.F("已切换到「{0}」，正在用新策略重新规划。", Localization.T(mode.ToDisplayName())), NoticeLevel.Info);
        return Task.CompletedTask;
    }

    private void OnPreviewHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PreviewHost == null) return;
        var width = e.NewSize.Width;
        if (width <= 0 || double.IsNaN(width) || double.IsInfinity(width)) return;
        var height = Math.Round(width * 9.0 / 16.0);
        height = Math.Clamp(height, 230, 560);
        if (Math.Abs(PreviewHost.Height - height) > 1.5) PreviewHost.Height = height;
    }

    // ==================================================================== 启动 / 暂停 / 发送指令

    private async void OnStartClick(object sender, RoutedEventArgs e) => await StartOrResumeAsync();

    private async void OnStartAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ComposerBox.FocusState != FocusState.Unfocused)
        {
            await SendComposerAsync();
            return;
        }
        await StartOrResumeAsync();
    }

    private async Task StartOrResumeAsync()
    {
        if (_starting || _isClosing) return;
        if (_runState == AgentRunState.Running) return;

        if (_loadedModel == null)
        {
            ShowToast(Localization.T("请先选择并加载模型，再开始游戏。"), NoticeLevel.Warning);
            OpenModelFlyout();
            return;
        }
        if (_selectedProcess == null)
        {
            ShowToast(Localization.T("请先选择要控制的游戏进程。"), NoticeLevel.Warning);
            OpenProcessFlyout();
            return;
        }

        // 先提交输入框里的频率（无效输入会恢复原值并提示），确保用最新设置创建运行时。
        ApplyFrequenciesFromInputs(showErrors: true);
        _starting = true;
        UpdateRunUi();
        try
        {
            if (_runtime == null)
            {
                var runtime = new AgentRuntime(_client, _settings, _selectedProcess, _loadedModel);
                WireRuntime(runtime);
                _runtime = runtime;

                if (_pendingDraftNotes.Count > 0)
                {
                    foreach (var note in _pendingDraftNotes) runtime.SendUserNote(note);
                    _pendingDraftNotes.Clear();
                }
            }
            else
            {
                _runtime.UpdateSettings(_settings);
            }

            var ok = await _runtime.StartOrResumeAsync();
            if (_isClosing) return;

            _runState = _runtime.State;
            if (!ok)
            {
                // 失败原因已由运行时以 Notice 形式写入日志；这里只同步按钮状态。
                _runState = _runtime.State;
            }
        }
        finally
        {
            _starting = false;
            if (!_isClosing) UpdateRunUi();
        }
    }

    private void OnPauseClick(object sender, RoutedEventArgs e) => PauseCurrent();

    private void OnPauseAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        PauseCurrent();
    }

    private void PauseCurrent()
    {
        if (_runtime == null || _runState != AgentRunState.Running) return;
        _runtime.Pause(); // 状态变化与日志由 StateChanged 回调统一处理
    }

    private void OnComposerTextChanged(object sender, TextChangedEventArgs e) => UpdateSendButtonState();

    private void OnComposerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = RunSafeAsync(SendComposerAsync);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            ComposerBox.Text = string.Empty;
            _composerAttachments.Clear();
            RenderComposerAttachments();
            UpdateSendButtonState();
            e.Handled = true;
        }
    }

    private async void OnSendClick(object sender, RoutedEventArgs e) => await RunSafeAsync(SendComposerAsync);

    // ------------------------------------------------------------ 附图：选择文件 / 粘贴截图

    private async void OnAttachImageClick(object sender, RoutedEventArgs e)
    {
        await RunSafeAsync(PickComposerImagesAsync);
    }

    private async Task PickComposerImagesAsync()
    {
        if (_composerAttachments.Count >= MaxComposerAttachments)
        {
            ShowToast(Localization.F("最多附带 {0} 张图片，请先移除一张再添加。", MaxComposerAttachments), NoticeLevel.Warning);
            return;
        }

        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail,
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary
        };
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".bmp");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

        var files = await picker.PickMultipleFilesAsync();
        if (files == null || files.Count == 0) return;

        foreach (var file in files)
        {
            if (_composerAttachments.Count >= MaxComposerAttachments)
            {
                ShowToast(Localization.F("最多附带 {0} 张图片，其余图片已忽略。", MaxComposerAttachments), NoticeLevel.Warning);
                break;
            }
            try
            {
                var buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
                if (buffer.Length > ImageAttachmentHelper.MaxFileBytes)
                {
                    ShowToast(Localization.F("图片「{0}」超过 {1} MB，已跳过。", file.Name, ImageAttachmentHelper.MaxFileBytes / 1024 / 1024), NoticeLevel.Warning);
                    continue;
                }
                var length = (int)buffer.Length;
                var bytes = new byte[length];
                using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer))
                {
                    reader.ReadBytes(bytes);
                }
                await AddComposerImageAsync(bytes, file.Name);
            }
            catch (Exception ex)
            {
                ShowToast(Localization.F("无法读取图片「{0}」：{1}", file.Name, FirstLine(ex.Message)), NoticeLevel.Warning);
            }
        }
    }

    private async void OnComposerPaste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            var package = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (package == null || !package.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap)) return;

            e.Handled = true;
            if (_composerAttachments.Count >= MaxComposerAttachments)
            {
                ShowToast(Localization.F("最多附带 {0} 张图片，请先移除一张再粘贴。", MaxComposerAttachments), NoticeLevel.Warning);
                return;
            }

            var reference = await package.GetBitmapAsync();
            if (reference == null) return;
            using var stream = await reference.OpenReadAsync();
            if (stream.Size > ImageAttachmentHelper.MaxFileBytes)
            {
                ShowToast(Localization.F("剪贴板图片超过 {0} MB，未添加。", ImageAttachmentHelper.MaxFileBytes / 1024 / 1024), NoticeLevel.Warning);
                return;
            }
            var length = (int)stream.Size;
            if (length <= 0) return;
            var bytes = new byte[length];
            using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
            {
                await reader.LoadAsync((uint)length);
                reader.ReadBytes(bytes);
            }
            await AddComposerImageAsync(bytes, Localization.T("剪贴板图片"));
        }
        catch (Exception ex)
        {
            if (!_isClosing) ShowToast(Localization.T("粘贴图片失败：") + FirstLine(ex.Message), NoticeLevel.Warning);
        }
    }

    private async Task AddComposerImageAsync(byte[] bytes, string name)
    {
        var prepared = await Task.Run(() => ImageAttachmentHelper.Prepare(bytes));
        var thumbnail = await DecodeJpegAsync(prepared.ThumbnailJpeg);
        _composerAttachments.Add(new ComposerAttachment
        {
            DataUrl = prepared.DataUrl,
            Thumbnail = thumbnail,
            Name = name
        });
        RenderComposerAttachments();
        UpdateSendButtonState();
    }

    private void OnRemoveAttachmentClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ComposerAttachment attachment })
            _composerAttachments.Remove(attachment);
        RenderComposerAttachments();
        UpdateSendButtonState();
    }

    private void RenderComposerAttachments()
    {
        if (ComposerAttachmentsPanel == null || ComposerAttachmentsScroll == null) return;
        ComposerAttachmentsPanel.Children.Clear();
        foreach (var attachment in _composerAttachments)
        {
            var chip = new Grid { Width = 48, Height = 48 };
            var border = new Border
            {
                Width = 48,
                Height = 48,
                CornerRadius = new CornerRadius(10),
                BorderBrush = ResBrush("GlassStrokeBrush"),
                BorderThickness = new Thickness(1),
                Background = new ImageBrush { ImageSource = attachment.Thumbnail, Stretch = Stretch.UniformToFill }
            };
            ToolTipService.SetToolTip(border, attachment.Name);
            chip.Children.Add(border);

            var remove = new Button
            {
                Width = 18,
                Height = 18,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 17, 17, 19)),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -6, -6, 0),
                Content = new FontIcon { Glyph = "\uE711", FontSize = 8, Foreground = WhiteBrush },
                Tag = attachment
            };
            ToolTipService.SetToolTip(remove, Localization.T("移除这张图片"));
            remove.Click += OnRemoveAttachmentClick;
            chip.Children.Add(remove);
            ComposerAttachmentsPanel.Children.Add(chip);
        }
        ComposerAttachmentsScroll.Visibility = _composerAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task SendComposerAsync()
    {
        var text = (ComposerBox.Text ?? string.Empty).Trim();
        if (text.Length == 0 && _composerAttachments.Count == 0) return;

        if (_loadedModel == null)
        {
            ShowToast(Localization.T("请先选择并加载模型，再发送指令。"), NoticeLevel.Warning);
            OpenModelFlyout();
            return;
        }
        if (_selectedProcess == null)
        {
            ShowToast(Localization.T("请先选择要控制的游戏进程。"), NoticeLevel.Warning);
            OpenProcessFlyout();
            return;
        }

        var thumbnails = _composerAttachments.Select(a => a.Thumbnail).ToList();
        var note = UserNote.FromImages(text, _composerAttachments.Select(a => a.DataUrl).ToList());
        ComposerBox.Text = string.Empty;
        _composerAttachments.Clear();
        RenderComposerAttachments();
        UpdateSendButtonState();
        AddUserNoteLog(note, thumbnails);

        if (_runtime == null)
        {
            _pendingDraftNotes.Add(note);
            ShowToast(Localization.T("已记录这条指令；点击「开始」后它会随第一轮请求发给模型。"), NoticeLevel.Success);
            return;
        }

        _runtime.SendUserNote(note);

        if (_runState == AgentRunState.Running)
        {
            ShowToast(Localization.T("已把补充指令交给模型，正在中止旧动作并重新规划。"), NoticeLevel.Success);
        }
        else if (_runState == AgentRunState.Paused && _pauseWasAutomatic)
        {
            ShowToast(Localization.T("已发送补充指令，正在把焦点切回游戏并继续运行…"), NoticeLevel.Success);
            var ok = await _runtime.StartOrResumeAsync();
            if (!ok && !_isClosing)
                ShowToast(Localization.T("指令已排队，但游戏窗口未能切回前台；请点击「继续」重试。"), NoticeLevel.Warning);
        }
        else
        {
            ShowToast(Localization.T("指令已排队，点击「继续」后会连同最新画面一起发给模型。"), NoticeLevel.Success);
        }
    }

    // ==================================================================== 运行时事件

    private void WireRuntime(AgentRuntime runtime)
    {
        runtime.PreviewReady += preview => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_runtime, runtime)) OnRuntimePreview(preview);
        });
        runtime.ThoughtReady += record => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_runtime, runtime)) OnRuntimeThought(record);
        });
        runtime.Notice += notice => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_runtime, runtime)) OnRuntimeNotice(notice);
        });
        runtime.PlanStarted += plan => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_runtime, runtime)) OnRuntimePlanStarted(plan);
        });
        runtime.ContextUsageChanged += usage => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_runtime, runtime)) OnRuntimeContextUsage(usage);
        });
        runtime.StateChanged += (state, automatic, reason) => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(_runtime, runtime)) OnRuntimeStateChanged(state, automatic, reason);
        });
    }

    private void OnRuntimePreview(FramePreview preview)
    {
        _pendingPreview = preview;
        if (_previewBusy) return;
        _ = DecodePreviewLoopAsync();
    }

    private async Task DecodePreviewLoopAsync()
    {
        _previewBusy = true;
        try
        {
            while (_pendingPreview != null && !_isClosing)
            {
                var preview = _pendingPreview;
                _pendingPreview = null;
                BitmapImage image;
                try
                {
                    image = await DecodeJpegAsync(preview.Jpeg);
                }
                catch
                {
                    continue;
                }
                if (_isClosing) break;

                PreviewImage.Source = image;
                PreviewImage.Visibility = Visibility.Visible;
                PreviewEmptyPanel.Visibility = Visibility.Collapsed;
                PreviewHost.Background = PreviewDarkBrush;
                PreviewCaptionChip.Visibility = Visibility.Visible;
                PreviewCaptionText.Text = Localization.F("最新画面 · 捕获 {0:0} ms · {1:HH:mm:ss}", preview.CaptureMs, DateTime.Now);
                if (_runState == AgentRunState.Running) PausedOverlay.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _previewBusy = false;
        }
    }

    private static async Task<BitmapImage> DecodeJpegAsync(byte[] jpeg)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(jpeg);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private void OnRuntimeStateChanged(AgentRunState state, bool automatic, string? reason)
    {
        _runState = state;
        if (state == AgentRunState.Running)
        {
            _pauseWasAutomatic = false;
        }
        else if (state == AgentRunState.Paused)
        {
            _pauseWasAutomatic = automatic;
            if (!string.IsNullOrWhiteSpace(reason))
            {
                AddNoticeLog(reason!, automatic ? NoticeLevel.Warning : NoticeLevel.Info);
                ShowToast(reason!, automatic ? NoticeLevel.Warning : NoticeLevel.Info);
            }
            else if (!automatic)
            {
                AddNoticeLog(Localization.T("已暂停，全部按键与鼠标键已释放。"), NoticeLevel.Info);
                ShowToast(Localization.T("已暂停，键鼠已释放。"), NoticeLevel.Success);
            }
        }
        UpdateRunUi();
    }

    private void OnRuntimeThought(ThoughtRecord record)
    {
        _turnCount = Math.Max(_turnCount, record.Turn);
        LogTurnCountText.Text = Localization.F("{0} 轮", _turnCount);
        AddThoughtCard(record);
    }

    private void OnRuntimePlanStarted(PlanExecution plan)
    {
        AddPlanLog(plan);
    }

    private void OnRuntimeNotice(AgentNotice notice)
    {
        AddNoticeLog(notice.Message, notice.Level);
        // 这些高频/嘈杂提示不弹 Toast。不论当前界面语言都做中英双语匹配，兼容切换语言前的旧日志。
        var noisy = notice.Message.StartsWith("游戏窗口已最小化", StringComparison.Ordinal)
                    || notice.Message.StartsWith("Game window is minimized", StringComparison.Ordinal)
                    || notice.Message.Contains("捕获失败", StringComparison.Ordinal)
                    || notice.Message.Contains("Screen capture failed", StringComparison.Ordinal)
                    || notice.Message.Contains("模型请求失败", StringComparison.Ordinal)
                    || notice.Message.Contains("Model request failed", StringComparison.Ordinal);
        if (notice.Level >= NoticeLevel.Warning && !noisy)
            ShowToast(FirstLine(notice.Message, 220), notice.Level);
    }

    private void OnRuntimeContextUsage(ContextUsage usage)
    {
        _lastUsage = usage;
        UpdateContextUi(usage);
    }

    // ==================================================================== 运行时生命周期

    private async Task DetachAndDisposeRuntimeAsync()
    {
        var runtime = _runtime;
        _runtime = null;
        _pendingPreview = null;
        if (runtime != null)
        {
            try
            {
                await runtime.DisposeAsync();
            }
            catch
            {
                // 清理失败不阻塞界面。
            }
        }
    }

    private async Task StopSessionAsync(bool clearPreview, bool clearLog, bool resetCounters)
    {
        await DetachAndDisposeRuntimeAsync();
        _runState = AgentRunState.Idle;
        _pauseWasAutomatic = false;
        _starting = false;

        if (clearPreview) ResetPreviewToEmpty();
        if (clearLog) ClearLogUi();
        if (resetCounters)
        {
            _turnCount = 0;
            _lastUsage = null;
            UpdateContextUi(null);
            if (LogTurnCountText != null) LogTurnCountText.Text = Localization.T("0 轮");
        }
        UpdateRunUi();
    }

    private void ResetPreviewToEmpty()
    {
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewEmptyPanel.Visibility = Visibility.Visible;
        PreviewHost.Background = ResBrush("PreviewFillBrush");
        PausedOverlay.Visibility = Visibility.Collapsed;
        PreviewCaptionChip.Visibility = Visibility.Collapsed;
        PreviewLiveText.Text = Localization.T("待机");
        PreviewLiveDot.Fill = ResBrush("InkQuaternaryBrush");
    }

    private void OnClearMemoryClick(object sender, RoutedEventArgs e)
    {
        if (_runState == AgentRunState.Running) return;
        _runtime?.ResetMemory();
        _pendingDraftNotes.Clear();
        _turnCount = 0;
        _lastUsage = null;
        UpdateContextUi(null);
        ClearLogUi();
        AddNoticeLog(Localization.T("已清空最近 24 秒画面、历史思考、预算状态与待发指令。"), NoticeLevel.Info);
        ShowToast(Localization.T("记忆与日志已清空，下一次开始会从全新状态规划。"), NoticeLevel.Success);
    }

    private void ClearLogUi()
    {
        LogStack.Children.Clear();
        LogEmptyPanel.Visibility = Visibility.Visible;
        ScrollBottomButton.Visibility = Visibility.Collapsed;
        LogTurnCountText.Text = Localization.T("0 轮");
        _autoScrollLog = true;
    }

    // ==================================================================== 进程选择

    private void OpenProcessFlyout() => ProcessPickerButton.Flyout?.ShowAt(ProcessPickerButton);
    private void HideProcessFlyout() => ProcessPickerButton.Flyout?.Hide();

    private void OnProcessPickerClick(object sender, RoutedEventArgs e)
    {
        // Flyout 会随按钮点击自动打开，Opening 事件里异步刷新窗口列表。
    }

    private void OnProcessFlyoutOpening(object sender, object e)
    {
        _ = RunSafeAsync(() => RefreshProcessesAsync(selectFromSettings: false));
    }

    private async void OnRefreshProcessClick(object sender, RoutedEventArgs e)
    {
        await RunSafeAsync(async () =>
        {
            await RefreshProcessesAsync(selectFromSettings: false);
            if (_processes.Count == 0) ShowToast(Localization.T("没有发现可控制的游戏窗口。请先启动游戏，并避免最小化。"), NoticeLevel.Warning);
        });
    }

    private async Task RefreshProcessesAsync(bool selectFromSettings)
    {
        _processesLoading = true;
        _processesError = null;
        BuildProcessListPanel();
        try
        {
            var list = await Task.Run(GameWindowEnumerator.Enumerate);
            if (_isClosing) return;
            _processes = list;
            if (_selectedProcess == null && selectFromSettings && !string.IsNullOrEmpty(_settings.LastProcessKey))
            {
                var saved = list.FirstOrDefault(p => p.Key == _settings.LastProcessKey);
                if (saved != null) _selectedProcess = saved;
            }
            if (_selectedProcess != null)
            {
                // 同步最新的窗口尺寸到提示文字（窗口可能被调整过大小）。
                var stillThere = list.FirstOrDefault(p => p.Handle == _selectedProcess.Handle);
                if (stillThere != null) _selectedProcess = stillThere;
            }
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            _processes = Array.Empty<GameProcessInfo>();
            _processesError = ex.Message;
        }
        finally
        {
            _processesLoading = false;
        }
        if (_isClosing) return;
        UpdateProcessUi();
        BuildProcessListPanel();
    }

    private void BuildProcessListPanel()
    {
        if (ProcessListPanel == null) return;
        ProcessListPanel.Children.Clear();

        if (_processesLoading)
        {
            ProcessListPanel.Children.Add(MakeFlyoutHint(Localization.T("正在读取窗口列表…")));
            return;
        }
        if (!string.IsNullOrEmpty(_processesError))
        {
            ProcessListPanel.Children.Add(MakeFlyoutHint(Localization.T("读取窗口列表失败：") + _processesError));
            return;
        }
        if (_processes.Count == 0)
        {
            ProcessListPanel.Children.Add(MakeFlyoutHint(Localization.T("没有发现可控制的游戏窗口。\n请先启动游戏（推荐无边框窗口或窗口化全屏），且不要最小化；然后点击右上角刷新。")));
            return;
        }

        var shown = 0;
        foreach (var process in _processes)
        {
            if (shown >= 60) break;
            var selected = _selectedProcess?.Handle == process.Handle;
            var row = new Button
            {
                Style = ResStyle("GlassPillButtonStyle"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = double.NaN,
                MinHeight = 0,
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Tag = process
            };
            row.Click += OnProcessRowClick;

            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = process.ProcessName,
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ResBrush("InkBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            left.Children.Add(new TextBlock
            {
                Text = process.WindowTitle,
                FontSize = 11,
                Foreground = ResBrush("InkTertiaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            content.Children.Add(left);

            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 2, 0) };
            if (selected)
            {
                right.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 11, Foreground = ResBrush("AccentGreenBrush") });
            }
            var meta = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            meta.Children.Add(new TextBlock
            {
                Text = $"{process.Width}×{process.Height}",
                FontSize = 10.5,
                FontFamily = Res<FontFamily>("MonoFont"),
                Foreground = ResBrush("InkSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Right
            });
            meta.Children.Add(new TextBlock
            {
                Text = $"PID {process.Pid}",
                FontSize = 10,
                Foreground = ResBrush("InkQuaternaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Right
            });
            right.Children.Add(meta);
            Grid.SetColumn(right, 1);
            content.Children.Add(right);

            row.Content = content;
            ProcessListPanel.Children.Add(row);
            shown++;
        }

        if (_processes.Count > shown)
        {
            ProcessListPanel.Children.Add(MakeFlyoutHint(Localization.F("仅显示前 {0} 个窗口（共 {1} 个）。", shown, _processes.Count)));
        }
    }

    private static TextBlock MakeFlyoutHint(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = (Brush)Application.Current.Resources["InkTertiaryBrush"],
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18,
        Margin = new Thickness(4, 8, 4, 8)
    };

    private async void OnProcessRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GameProcessInfo process }) return;
        HideProcessFlyout();
        await RunSafeAsync(() => SelectProcessAsync(process));
    }

    private async Task SelectProcessAsync(GameProcessInfo process)
    {
        if (_selectedProcess?.Handle == process.Handle)
        {
            UpdateProcessUi();
            return;
        }

        var hadSession = _runtime != null || PreviewImage.Source != null || LogStack.Children.Count > 1;
        await StopSessionAsync(clearPreview: true, clearLog: hadSession, resetCounters: true);

        _selectedProcess = process;
        _settings.LastProcessKey = process.Key;
        UpdateProcessUi();
        UpdateRunUi();
        ScheduleSave();

        if (hadSession)
            AddNoticeLog(Localization.F("已切换到「{0}」，上一局会话的画面、思考与日志已清空。", process.ProcessName), NoticeLevel.Info);
        else
            AddNoticeLog(Localization.F("已选择「{0}」（{1}×{2}）。加载模型后即可开始。", process.ProcessName, process.Width, process.Height), NoticeLevel.Info);
        ShowToast(Localization.F("已选择 {0}", process.ProcessName), NoticeLevel.Success);
    }

    // ==================================================================== 模型选择 / 加载 / 卸载

    private void OpenModelFlyout() => ModelPickerButton.Flyout?.ShowAt(ModelPickerButton);
    private void HideModelFlyout() => ModelPickerButton.Flyout?.Hide();

    private void OnModelPickerClick(object sender, RoutedEventArgs e)
    {
        // Flyout 随点击自动打开；Opening 中刷新模型列表。
    }

    private void OnOpenModelPickerAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ModelPickerButton.IsEnabled) OpenModelFlyout();
    }

    private void OnModelFlyoutOpening(object sender, object e)
    {
        UpdateModelFlyoutTexts();
        _ = RunSafeAsync(() => RefreshModelsAsync(announce: false));
    }

    private async void OnRefreshModelsClick(object sender, RoutedEventArgs e)
    {
        await RunSafeAsync(() => RefreshModelsAsync(announce: true));
    }

    private async Task RefreshModelsAsync(bool announce)
    {
        if (_modelsLoading || _isClosing) return;
        _modelsLoading = true;
        _modelsError = null;
        UpdateModelFlyoutTexts();
        BuildModelListPanel();

        try
        {
            var list = await _client.ListModelsAsync(ProviderConfig.FromSettings(_settings));
            if (_isClosing) return;
            _availableModels = list.ToList();
            _modelsError = null;
            AutoSelectModelIfNeeded();
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            _availableModels = new List<ModelInfo>();
            _modelsError = FirstLine(ex.Message);
            if (announce) ShowToast(Localization.T("读取模型列表失败，请检查服务地址或模型服务是否启动。"), NoticeLevel.Error);
        }
        finally
        {
            if (!_isClosing)
            {
                _modelsLoading = false;
                UpdateModelFlightStateAfterList();
            }
        }
    }

    private void UpdateModelFlightStateAfterList()
    {
        UpdateModelFlyoutTexts();
        UpdateModelUi();
        BuildModelListPanel();
    }

    private void AutoSelectModelIfNeeded()
    {
        if (_availableModels.Count == 0) return;
        var selected = _settings.SelectedModel;
        // 已加载的模型必须保持选中；否则在选择为空或不在列表时自动落到第一个可用模型。
        if (!string.IsNullOrEmpty(_loadedModel))
        {
            if (_loadedModel != selected && _availableModels.Any(m => m.Id == _loadedModel))
                _settings.SelectedModel = _loadedModel;
            return;
        }
        if (string.IsNullOrEmpty(selected) || !_availableModels.Any(m => string.Equals(m.Id, selected, StringComparison.Ordinal)))
        {
            _settings.SelectedModel = _availableModels[0].Id;
            ScheduleSave();
        }
    }

    private void BuildModelListPanel()
    {
        if (ModelListPanel == null) return;
        ModelListPanel.Children.Clear();
        UpdateModelFlyoutTexts();

        if (_modelsLoading)
        {
            ModelListPanel.Children.Add(MakeFlyoutHint(Localization.T("正在读取模型列表…")));
            return;
        }
        if (!string.IsNullOrEmpty(_modelsError))
        {
            ModelListPanel.Children.Add(MakeFlyoutHint(Localization.T("无法获取模型列表。\n• Ollama：确认已运行 ollama serve，并至少拉取一个视觉模型，例如：ollama pull qwen2.5vl:7b\n• OpenAI 兼容：确认服务地址与 API Key，然后点右上角刷新。\n\n错误信息：") + _modelsError));
            return;
        }
        if (_availableModels.Count == 0)
        {
            ModelListPanel.Children.Add(MakeFlyoutHint(_settings.ProviderKind == ModelProvider.Ollama
                ? Localization.T("还没有可用模型。在终端执行：\n  ollama pull qwen2.5vl:7b\n（或其他支持图像输入的模型），然后点右上角刷新。")
                : Localization.T("服务返回了空列表。请确认模型已加载，然后点右上角刷新。")));
            return;
        }

        foreach (var model in _availableModels)
        {
            var isSelected = string.Equals(model.Id, _settings.SelectedModel, StringComparison.Ordinal);
            var isLoaded = string.Equals(model.Id, _loadedModel, StringComparison.Ordinal);
            var isLoading = _loadingInProgress && string.Equals(model.Id, _loadingModel, StringComparison.Ordinal);

            var row = new Button
            {
                Style = ResStyle("GlassPillButtonStyle"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = double.NaN,
                MinHeight = 0,
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(14),
                Background = isSelected ? ResBrush("GlassFieldFillBrush") : new SolidColorBrush(Colors.Transparent),
                BorderBrush = isSelected ? ResBrush("GlassStrokeBrush") : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(isSelected ? 1 : 0),
                Tag = model.Id,
                IsEnabled = !_loadingInProgress && !_unloadingInProgress
            };
            row.Click += OnModelRowClick;

            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = model.Id,
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ResBrush("InkBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (!string.IsNullOrWhiteSpace(model.ShortMeta))
            {
                left.Children.Add(new TextBlock
                {
                    Text = model.ShortMeta,
                    FontSize = 10.5,
                    Foreground = ResBrush("InkTertiaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            content.Children.Add(left);

            var badge = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) };
            if (isLoaded)
            {
                badge.Children.Add(new Ellipse { Width = 6.5, Height = 6.5, Fill = ResBrush("AccentGreenBrush"), VerticalAlignment = VerticalAlignment.Center });
                badge.Children.Add(new TextBlock { Text = Localization.T("已加载"), FontSize = 10.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = ResBrush("AccentGreenBrush") });
            }
            else if (isLoading)
            {
                badge.Children.Add(new TextBlock { Text = Localization.T("加载中…"), FontSize = 10.5, Foreground = ResBrush("AccentAmberBrush") });
            }
            else if (isSelected)
            {
                badge.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 11, Foreground = ResBrush("InkSecondaryBrush") });
                badge.Children.Add(new TextBlock { Text = Localization.T("已选择"), FontSize = 10.5, Foreground = ResBrush("InkSecondaryBrush") });
            }
            Grid.SetColumn(badge, 1);
            content.Children.Add(badge);

            row.Content = content;
            ModelListPanel.Children.Add(row);
        }
    }

    private async void OnModelRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string modelId }) return;
        await RunSafeAsync(() => SelectModelAsync(modelId));
    }

    private async Task SelectModelAsync(string modelId)
    {
        HideModelFlyout();
        if (_loadingInProgress || _unloadingInProgress) return;
        if (string.Equals(modelId, _settings.SelectedModel, StringComparison.Ordinal)) return;

        var oldLoaded = _loadedModel;
        if (!string.IsNullOrEmpty(oldLoaded) && !string.Equals(oldLoaded, modelId, StringComparison.Ordinal))
        {
            await StopSessionAsync(clearPreview: true, clearLog: true, resetCounters: true);
            _loadedModel = null;
            UpdateModelUi();
            UpdateHeaderStatus();
            try
            {
                var result = await _client.UnloadModelAsync(ProviderConfig.FromSettings(_settings), oldLoaded);
                if (_isClosing) return;
                AddNoticeLog(Localization.F("更换模型：{0}", result.Message), NoticeLevel.Info);
            }
            catch (Exception ex)
            {
                if (_isClosing) return;
                AddNoticeLog(Localization.F("更换模型时自动卸载 {0} 失败：{1}。旧模型可能仍占用显存，可稍后重试。", oldLoaded, ex.Message), NoticeLevel.Warning);
            }
        }

        _settings.SelectedModel = modelId;
        UpdateModelUi();
        UpdateHeaderStatus();
        UpdateRunUi();
        ScheduleSave();
        ShowToast(string.IsNullOrEmpty(oldLoaded)
            ? Localization.F("已选择 {0}，点击「加载模型」载入。", modelId)
            : Localization.F("已切换为 {0}，点击「加载模型」后生效。", modelId), NoticeLevel.Info);
    }

    private async void OnLoadModelClick(object sender, RoutedEventArgs e)
    {
        await RunSafeAsync(LoadSelectedModelAsync);
    }

    private async Task LoadSelectedModelAsync()
    {
        if (_loadingInProgress || _unloadingInProgress) return;
        var model = _settings.SelectedModel;
        if (string.IsNullOrWhiteSpace(model))
        {
            ShowToast(Localization.T("请先选择要加载的模型，再点击「加载模型」。"), NoticeLevel.Warning);
            OpenModelFlyout();
            return;
        }
        if (string.Equals(model, _loadedModel, StringComparison.Ordinal))
        {
            ShowToast(Localization.F("{0} 已经加载好了，可以直接开始。", model), NoticeLevel.Info);
            return;
        }

        HideModelFlyout();
        _loadingInProgress = true;
        _loadingModel = model;
        _modelOpCts?.Dispose();
        _modelOpCts = new CancellationTokenSource();
        UpdateModelUi();
        UpdateHeaderStatus();
        BuildModelListPanel();
        AddNoticeLog(Localization.F("正在加载模型 {0} …（首次载入可能需要几十秒）", model), NoticeLevel.Info);
        ShowToast(Localization.F("正在加载 {0} …", model), NoticeLevel.Info);

        try
        {
            var result = await _client.LoadModelAsync(ProviderConfig.FromSettings(_settings), model, _settings.ContextLengthK, _modelOpCts.Token);
            if (_isClosing) return;
            _loadedModel = model;
            AddNoticeLog(Localization.F("模型 {0} 已就绪：{1}", model, result.Message), NoticeLevel.Success);
            ShowToast($"{model} " + FirstLine(result.Message, 120), NoticeLevel.Success);
        }
        catch (OperationCanceledException)
        {
            if (!_isClosing) AddNoticeLog(Localization.T("模型加载已取消。"), NoticeLevel.Warning);
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            AddNoticeLog(Localization.F("加载模型 {0} 失败：{1}", model, ex.Message), NoticeLevel.Error);
            ShowToast(Localization.T("加载模型失败：") + FirstLine(ex.Message, 160), NoticeLevel.Error);
        }
        finally
        {
            if (!_isClosing)
            {
                _loadingInProgress = false;
                _loadingModel = null;
                UpdateModelUi();
                UpdateHeaderStatus();
                UpdateRunUi();
                BuildModelListPanel();
            }
        }
    }

    private async void OnUnloadModelClick(object sender, RoutedEventArgs e)
    {
        await RunSafeAsync(UnloadCurrentModelAsync);
    }

    private async Task UnloadCurrentModelAsync()
    {
        if (_loadingInProgress || _unloadingInProgress) return;
        var model = _loadedModel;
        if (string.IsNullOrEmpty(model))
        {
            ShowToast(Localization.T("当前没有已加载的模型。"), NoticeLevel.Info);
            return;
        }

        // 先安全停止会话（释放键鼠、取消在途推理），再卸载模型。
        await StopSessionAsync(clearPreview: true, clearLog: true, resetCounters: true);
        _unloadingInProgress = true;
        _modelOpCts?.Dispose();
        _modelOpCts = new CancellationTokenSource();
        UpdateModelUi();
        UpdateHeaderStatus();
        AddNoticeLog(Localization.F("正在卸载模型 {0} …", model), NoticeLevel.Info);
        ShowToast(Localization.F("正在卸载 {0} …", model), NoticeLevel.Info);

        try
        {
            var result = await _client.UnloadModelAsync(ProviderConfig.FromSettings(_settings), model, _modelOpCts.Token);
            if (_isClosing) return;
            _loadedModel = null;
            AddNoticeLog(result.Message, NoticeLevel.Success);
            ShowToast(FirstLine(result.Message, 180), NoticeLevel.Success);
        }
        catch (OperationCanceledException)
        {
            if (!_isClosing) AddNoticeLog(Localization.T("模型卸载已取消。"), NoticeLevel.Warning);
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            AddNoticeLog(Localization.F("卸载模型 {0} 失败：{1}", model, ex.Message), NoticeLevel.Error);
            ShowToast(Localization.T("卸载模型失败：") + FirstLine(ex.Message, 160), NoticeLevel.Error);
        }
        finally
        {
            if (!_isClosing)
            {
                _unloadingInProgress = false;
                UpdateModelUi();
                UpdateHeaderStatus();
                UpdateRunUi();
                BuildModelListPanel();
            }
        }
    }

    // ==================================================================== 模型服务设置

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        // Flyout 自动打开；PopulateSettingsFlyout 由 SettingsFlyout.Opening 触发。
    }

    private void PopulateSettingsFlyout()
    {
        _settingsDraftProvider = _settings.ProviderKind;
        SettingsBaseUrlBox.Text = _settings.BaseUrl;
        SettingsApiKeyBox.Text = _settings.ApiKey;
        SettingsExtraBodyBox.Text = _settings.ExtraBodyJson;
        SettingsErrorText.Visibility = Visibility.Collapsed;
        UpdateSettingsProviderUi();
    }

    private void OnSettingsProviderOllamaClick(object sender, RoutedEventArgs e)
    {
        SwitchSettingsDraftProvider(ModelProvider.Ollama);
    }

    private void OnSettingsProviderOpenAiClick(object sender, RoutedEventArgs e)
    {
        SwitchSettingsDraftProvider(ModelProvider.OpenAICompatible);
    }

    private void SwitchSettingsDraftProvider(ModelProvider provider)
    {
        if (_settingsDraftProvider == provider) return;

        var currentUrl = (SettingsBaseUrlBox.Text ?? string.Empty).Trim().TrimEnd('/');
        if (provider == ModelProvider.OpenAICompatible && (currentUrl.Length == 0 || string.Equals(currentUrl, DefaultOllamaUrl, StringComparison.OrdinalIgnoreCase)))
            SettingsBaseUrlBox.Text = DefaultOpenAiUrl;
        else if (provider == ModelProvider.Ollama && (currentUrl.Length == 0 || string.Equals(currentUrl, DefaultOpenAiUrl, StringComparison.OrdinalIgnoreCase)))
            SettingsBaseUrlBox.Text = DefaultOllamaUrl;

        _settingsDraftProvider = provider;
        SettingsErrorText.Visibility = Visibility.Collapsed;
        UpdateSettingsProviderUi();
    }

    private void UpdateSettingsProviderUi()
    {
        var ollama = _settingsDraftProvider == ModelProvider.Ollama;
        SettingsOllamaButton.Style = ResStyle(ollama ? "PrimaryPillButtonStyle" : "GlassPillButtonStyle");
        SettingsOpenAiButton.Style = ResStyle(ollama ? "GlassPillButtonStyle" : "PrimaryPillButtonStyle");
        SettingsBaseUrlBox.PlaceholderText = ollama ? DefaultOllamaUrl : DefaultOpenAiUrl;
        SettingsProviderHint.Text = ollama
            ? Localization.T("默认 http://127.0.0.1:11434。也可以只填根地址，程序会自动补全 /v1/chat/completions 与 /api/*。")
            : Localization.T("例如 http://127.0.0.1:8000/v1 或 https://api.example.com/v1；只填根地址时会自动补 /v1。");
    }

    private void OnSettingsCancelClick(object sender, RoutedEventArgs e) => SettingsFlyout.Hide();

    private async void OnSettingsSaveClick(object sender, RoutedEventArgs e)
    {
        await RunSafeAsync(SaveSettingsFlyoutAsync);
    }

    private async Task SaveSettingsFlyoutAsync()
    {
        if (_loadingInProgress || _unloadingInProgress)
        {
            ShowSettingsError(Localization.T("模型正在加载或卸载，请等它完成后再保存设置。"));
            return;
        }

        var newBaseUrl = (SettingsBaseUrlBox.Text ?? string.Empty).Trim().TrimEnd('/');
        if (!SettingsValidator.TryValidateBaseUrl(newBaseUrl, out var urlError))
        {
            ShowSettingsError(LocalizeSettingError(urlError));
            return;
        }
        var newExtra = (SettingsExtraBodyBox.Text ?? string.Empty).Trim();
        if (!SettingsValidator.TryValidateExtraBody(newExtra, out var extraError))
        {
            ShowSettingsError(LocalizeSettingError(extraError));
            return;
        }

        var newProvider = _settingsDraftProvider;
        var newApiKey = (SettingsApiKeyBox.Text ?? string.Empty).Trim();
        var oldProvider = _settings.ProviderKind;
        var oldBaseUrl = _settings.BaseUrl;
        var oldApiKey = _settings.ApiKey;
        var oldExtra = _settings.ExtraBodyJson;
        var endpointChanged = oldProvider != newProvider
                              || !string.Equals(oldBaseUrl, newBaseUrl, StringComparison.OrdinalIgnoreCase)
                              || !string.Equals(oldApiKey, newApiKey, StringComparison.Ordinal);

        SettingsFlyout.Hide();

        // 地址 / 服务商 / 密钥变化时，旧模型所在的服务已改变：停止会话并尽力卸载旧模型。
        if (endpointChanged && (!string.IsNullOrEmpty(_loadedModel) || _runtime != null))
        {
            var oldModel = _loadedModel;
            await StopSessionAsync(clearPreview: true, clearLog: true, resetCounters: true);
            _loadedModel = null;
            UpdateModelUi();
            UpdateHeaderStatus();
            if (!string.IsNullOrEmpty(oldModel))
            {
                try
                {
                    await _client.UnloadModelAsync(new ProviderConfig(oldProvider, oldBaseUrl, oldApiKey, oldExtra), oldModel);
                    if (_isClosing) return;
                    AddNoticeLog(Localization.F("模型服务已更改：已自动卸载旧服务上的 {0}。", oldModel), NoticeLevel.Info);
                }
                catch (Exception ex)
                {
                    if (_isClosing) return;
                    AddNoticeLog(Localization.F("模型服务已更改；旧模型 {0} 自动卸载未成功（{1}），它可能仍在旧服务中占用显存。", oldModel, ex.Message), NoticeLevel.Warning);
                }
            }
        }

        _settings.Provider = newProvider == ModelProvider.OpenAICompatible ? "openai" : "ollama";
        _settings.BaseUrl = newBaseUrl;
        _settings.ApiKey = newApiKey;
        _settings.ExtraBodyJson = newExtra;
        _runtime?.UpdateSettings(_settings);
        ScheduleSave();
        UpdateModelUi();
        UpdateHeaderStatus();
        UpdateRunUi();

        if (endpointChanged)
        {
            // 模型列表属于旧服务，清空后重新读取；已选模型若不在新列表里会自动落到第一个可用模型。
            _availableModels = new List<ModelInfo>();
            _modelsError = null;
            UpdateModelFlyoutTexts();
            BuildModelListPanel();
            ShowToast(Localization.T("模型服务已更新，正在刷新模型列表…"), NoticeLevel.Success);
            await RefreshModelsAsync(announce: false);
            ShowToast(_loadedModel == null
                ? Localization.T("模型服务已更新。请选择并加载模型。")
                : Localization.T("附加参数已更新。"), NoticeLevel.Success);
        }
        else
        {
            ShowToast(Localization.T("模型服务设置已保存。"), NoticeLevel.Success);
        }
    }

    private void ShowSettingsError(string message)
    {
        SettingsErrorText.Text = message;
        SettingsErrorText.Visibility = Visibility.Visible;
    }

    // ==================================================================== 日志界面构建

    private void AddLogElement(FrameworkElement element)
    {
        LogStack.Children.Add(element);
        LogEmptyPanel.Visibility = Visibility.Collapsed;
        if (_autoScrollLog) ScrollLogToBottom();
    }

    private void ScrollLogToBottom()
    {
        if (LogScroll == null) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_autoScrollLog && !_isClosing) LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, true);
        });
    }

    private void OnLogScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (LogScroll == null || LogEmptyPanel.Visibility == Visibility.Visible) return;
        var nearBottom = LogScroll.ScrollableHeight - LogScroll.VerticalOffset <= 32;
        _autoScrollLog = nearBottom;
        ScrollBottomButton.Visibility = nearBottom ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnScrollBottomClick(object sender, RoutedEventArgs e)
    {
        _autoScrollLog = true;
        ScrollBottomButton.Visibility = Visibility.Collapsed;
        ScrollLogToBottom();
    }

    private static Border MakeChip(string text, Brush background, Brush foreground, double fontSize = 10.5, double padH = 7, double padV = 2.5, double corner = 9)
    {
        return new Border
        {
            Background = background,
            CornerRadius = new CornerRadius(corner),
            Padding = new Thickness(padH, padV, padH, padV + 0.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = foreground,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private void AddThoughtCard(ThoughtRecord record)
    {
        var parsed = record.ParseOk;
        var card = new Border
        {
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12, 10, 12, 10),
            BorderThickness = new Thickness(1),
            Background = parsed ? new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)) : ResBrush("AccentAmberSoftBrush"),
            BorderBrush = parsed ? ResBrush("GlassStrokeSoftBrush") : ResBrush("AccentAmberStrokeBrush")
        };

        var root = new StackPanel { Spacing = 7 };

        // ---- 头部：模式/档位 chip + 置信度 + 轮次/耗时
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (!parsed)
        {
            headerLeft.Children.Add(MakeChip(Localization.T("输出无效 · 自动重试"), ResBrush("AccentAmberStrokeBrush"), AmberTextBrush));
        }
        else if (record.Mode == AgentMode.Instant)
        {
            headerLeft.Children.Add(MakeChip(Localization.T("瞬时动作"), ResBrush("SoftFillBrush"), ResBrush("InkSecondaryBrush")));
            headerLeft.Children.Add(MakeChip(Localization.F("本拍输出 {0} ", record.ThinkBudgetOrZero()), ResBrush("SoftFillBrush"), ResBrush("InkTertiaryBrush")));
        }
        else
        {
            var tierLabel = record.Tier switch
            {
                ThinkingTier.High => Localization.T("深度思考"),
                ThinkingTier.Medium => Localization.T("标准思考"),
                ThinkingTier.Low => Localization.T("轻量思考"),
                ThinkingTier.Minimal => Localization.T("极简思考"),
                _ => Localization.T("动态思考")
            };
            headerLeft.Children.Add(MakeChip(tierLabel, ResBrush("InkBrush"), WhiteBrush));
            if (record.ThinkingBudgetTokens > 0)
                headerLeft.Children.Add(MakeChip(Localization.F("预算 {0}", record.ThinkingBudgetTokens), ResBrush("SoftFillBrush"), ResBrush("InkTertiaryBrush")));
            headerLeft.Children.Add(MakeChip(Localization.F("置信度 {0:0.00}", record.Confidence),
                record.Confidence < 0.6 ? ResBrush("AccentAmberSoftBrush") : ResBrush("SoftFillBrush"),
                record.Confidence < 0.6 ? AmberTextBrush : ResBrush("InkSecondaryBrush")));
        }
        header.Children.Add(headerLeft);

        var metaText = parsed
            ? Localization.F("第 {0} 轮 · {1:0} ms", record.Turn, record.LatencyMs)
            : Localization.F("第 {0} 轮 · 无效输出 · {1:0} ms", record.Turn, record.LatencyMs);
        var meta = new TextBlock
        {
            Text = metaText,
            FontSize = 10.5,
            Foreground = parsed ? ResBrush("InkQuaternaryBrush") : AmberTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(meta, 2);
        header.Children.Add(meta);
        root.Children.Add(header);

        if (!parsed)
        {
            root.Children.Add(new TextBlock
            {
                Text = record.ParseError ?? Localization.T("模型输出无法解析为合法动作计划。"),
                FontSize = 12.3,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = AmberTextBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19
            });
            if (!string.IsNullOrWhiteSpace(record.RawSnippet))
            {
                root.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(9, 6, 9, 6),
                    Child = new TextBlock
                    {
                        Text = Localization.T("原始输出片段：") + record.RawSnippet,
                        FontFamily = Res<FontFamily>("MonoFont"),
                        FontSize = 11,
                        Foreground = ResBrush("InkSecondaryBrush"),
                        TextWrapping = TextWrapping.Wrap,
                        MaxLines = 4,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        LineHeight = 17
                    }
                });
            }
        }
        else
        {
            // ---- 思考正文
            if (!string.IsNullOrWhiteSpace(record.Think))
            {
                root.Children.Add(new TextBlock
                {
                    Text = record.Think,
                    FontSize = 12.6,
                    Foreground = ResBrush("InkBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 20.5
                });
            }
            else if (record.Mode == AgentMode.Adaptive)
            {
                root.Children.Add(new TextBlock
                {
                    Text = Localization.T("（本轮未返回思考内容，直接给出了动作）"),
                    FontSize = 12,
                    FontStyle = Windows.UI.Text.FontStyle.Italic,
                    Foreground = ResBrush("InkQuaternaryBrush")
                });
            }

            // ---- 长期记忆锚点
            if (!string.IsNullOrWhiteSpace(record.Memory))
            {
                var memoryGrid = new Grid();
                memoryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
                memoryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var bar = new Border { Width = 3, CornerRadius = new CornerRadius(1.5), Background = ResBrush("InkTertiaryBrush"), HorizontalAlignment = HorizontalAlignment.Left };
                memoryGrid.Children.Add(bar);
                var memText = new TextBlock
                {
                    Text = Localization.T("记忆锚点 · ") + record.Memory,
                    FontSize = 11.4,
                    Foreground = ResBrush("InkSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17.5
                };
                Grid.SetColumn(memText, 1);
                memoryGrid.Children.Add(memText);
                root.Children.Add(new Border
                {
                    Background = ResBrush("SoftFillBrush"),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(9, 6, 9, 6),
                    Child = memoryGrid
                });
            }

            // ---- 动作摘要
            if (!string.IsNullOrWhiteSpace(record.ActionsSummary))
            {
                var actionGrid = new Grid();
                actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var label = new TextBlock
                {
                    Text = Localization.T("动作"),
                    FontSize = 10.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = ResBrush("InkTertiaryBrush"),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2.5, 8, 0)
                };
                actionGrid.Children.Add(label);
                var summary = new TextBlock
                {
                    Text = record.ActionsSummary,
                    FontSize = 11.6,
                    FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                    Foreground = ResBrush("InkSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 18
                };
                Grid.SetColumn(summary, 1);
                actionGrid.Children.Add(summary);
                root.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0x99, 0xF2, 0xF3, 0xF6)),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(9, 6, 9, 6),
                    Child = actionGrid
                });
            }
        }

        card.Child = root;
        AddLogElement(card);
    }

    private void AddPlanLog(PlanExecution plan)
    {
        var row = new Grid { Margin = new Thickness(4, 1, 4, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var bullet = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = plan.IsObserveOnly ? ResBrush("SoftFillHoverBrush") : ResBrush("InkBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 8, 0)
        };
        bullet.Child = new FontIcon
        {
            Glyph = "\uE768",
            FontSize = 8.5,
            Foreground = plan.IsObserveOnly ? ResBrush("InkSecondaryBrush") : WhiteBrush
        };
        row.Children.Add(bullet);

        var stack = new StackPanel { Spacing = 1 };
        var title = plan.IsObserveOnly
            ? Localization.F("观察等待 · 第 {0} 轮未安排键鼠输入", plan.Turn)
            : Localization.F("执行计划 #{0} · {1} 步 · {2} ms", plan.PlanId, plan.Steps, plan.DurationMs);
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 11.8,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ResBrush("InkSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        if (!plan.IsObserveOnly)
        {
            stack.Children.Add(new TextBlock
            {
                Text = plan.ActionsSummary,
                FontSize = 11,
                Foreground = ResBrush("InkTertiaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 17,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        Grid.SetColumn(stack, 1);
        row.Children.Add(stack);

        var time = new TextBlock
        {
            Text = plan.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            FontFamily = Res<FontFamily>("MonoFont"),
            FontSize = 9.5,
            Foreground = ResBrush("InkQuaternaryBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 3, 0, 0)
        };
        Grid.SetColumn(time, 2);
        row.Children.Add(time);

        AddLogElement(row);
    }

    private void AddNoticeLog(string message, NoticeLevel level)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var brush = level switch
        {
            NoticeLevel.Success => ResBrush("AccentGreenBrush"),
            NoticeLevel.Warning => ResBrush("AccentAmberBrush"),
            NoticeLevel.Error => ResBrush("AccentRedBrush"),
            _ => ResBrush("InkQuaternaryBrush")
        };
        var textBrush = level switch
        {
            NoticeLevel.Warning => AmberTextBrush,
            NoticeLevel.Error => ResBrush("AccentRedBrush"),
            _ => ResBrush("InkSecondaryBrush")
        };

        var row = new Grid { Margin = new Thickness(6, 2, 4, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new Ellipse { Width = 6, Height = 6, Fill = brush, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 6, 9, 0) };
        row.Children.Add(dot);
        var text = new TextBlock
        {
            Text = message,
            FontSize = 11.6,
            Foreground = textBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18
        };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        AddLogElement(row);
    }

    private void AddUserNoteLog(UserNote note, IReadOnlyList<BitmapImage>? thumbnails = null)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = Localization.F("你 · {0:HH:mm:ss}", DateTime.Now),
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromArgb(0xB3, 255, 255, 255))
        });
        if (thumbnails != null && thumbnails.Count > 0)
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var thumbnail in thumbnails)
            {
                strip.Children.Add(new Border
                {
                    Width = 56,
                    Height = 56,
                    CornerRadius = new CornerRadius(9),
                    Background = new ImageBrush { ImageSource = thumbnail, Stretch = Stretch.UniformToFill }
                });
            }
            panel.Children.Add(strip);
        }
        var caption = (note.Text ?? string.Empty).Trim();
        if (caption.Length == 0 && thumbnails is { Count: > 0 })
            caption = Localization.F("发送了 {0} 张图片", thumbnails.Count);
        if (caption.Length > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = caption,
                FontSize = 12.3,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                Foreground = WhiteBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19
            });
        }

        var bubble = new Border
        {
            Background = ResBrush("InkBrush"),
            CornerRadius = new CornerRadius(15, 15, 5, 15),
            Padding = new Thickness(12, 8, 12, 9),
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 470,
            Child = panel
        };
        AddLogElement(bubble);
    }

    // ==================================================================== 界面语言

    /// <summary>界面语言切换或启动时刷新全部界面文案：先写入 XAML 静态文案，再调用各动态刷新方法。</summary>
    private void ApplyLanguage()
    {
        if (Root == null) return;

        // ---- XAML 中的静态文案（以 XAML 里的中文原文为键） ----
        Loc00.Text = Localization.T("通用游戏智能体");
        HeaderStatusText.Text = Localization.T("待机");
        Loc01.Text = Localization.T("选择控制的游戏进程");
        ToolTipService.SetToolTip(ProcessPickerButton, Localization.T("选择要让智能体游玩的游戏窗口"));
        ProcessPickerText.Text = Localization.T("选择游戏进程");
        Loc02.Text = Localization.T("选择游戏窗口");
        Loc03.Text = Localization.T("只列出可见、未最小化且有标题的桌面窗口");
        ToolTipService.SetToolTip(Loc04, Localization.T("刷新窗口列表"));
        ToolTipService.SetToolTip(RefreshProcessButton, Localization.T("刷新窗口列表"));
        ProcessHintText.Text = Localization.T("未选择窗口");
        Loc05.Text = Localization.T("模型观察的频率");
        ToolTipService.SetToolTip(ObserveHzBox, Localization.T("0.5–10 Hz，默认 5 Hz"));
        ObserveHintText.Text = Localization.T("0.5–10 Hz · 每 0.2 秒读取一帧 1280×720 画面");
        Loc06.Text = Localization.T("键鼠操作频率");
        ToolTipService.SetToolTip(ActionHzBox, Localization.T("5–60 Hz，默认 30 Hz"));
        ActionHintText.Text = Localization.T("5–60 Hz · 每 33 毫秒执行一拍键鼠动作");
        Loc07.Text = Localization.T("模型上下文长度");
        ToolTipService.SetToolTip(ContextSlider, Localization.T("上下文预算 8K–256K，步进 8K"));
        ContextHintText.Text = Localization.T("上下文占满前优先保留任务、关键记忆与最近思考");
        Loc08.Text = Localization.T("运行模式");
        AdaptiveModeButton.Content = Localization.T("动态思考");
        ToolTipService.SetToolTip(AdaptiveModeButton, Localization.T("Adaptive Thinking：先思考再行动，按置信度动态分配思考深度"));
        InstantModeButton.Content = Localization.T("瞬时动作");
        ToolTipService.SetToolTip(InstantModeButton, Localization.T("Instant：不思考，直接输出最短动作，延迟最低"));
        ModeDescriptionText.Text = Localization.T("先思考再行动 · 动态分配思考深度\n附带 24 秒记忆拼图与长程思考，适合探索与解谜");
        Loc09.Text = Localization.T("快捷键");
        Loc10.Text = Localization.T("打开模型选择");
        Loc11.Text = Localization.T("开始 / 继续（输入框内为发送）");
        Loc12.Text = Localization.T("暂停并释放按键");
        ToolTipService.SetToolTip(ModelPickerButton, Localization.T("选择要加载的模型（Ctrl+L）"));
        ModelPickerText.Text = Localization.T("选择要加载的模型");
        Loc13.Text = Localization.T("选择要加载的模型");
        ToolTipService.SetToolTip(Loc14, Localization.T("刷新模型列表（Ctrl+L）"));
        ToolTipService.SetToolTip(LoadModelButton, Localization.T("加载所选模型到显存（Ollama）或校验远端接口（OpenAI 兼容）"));
        LoadButtonText.Text = Localization.T("加载模型");
        ToolTipService.SetToolTip(UnloadModelButton, Localization.T("卸载模型并释放显存（运行中会先安全停止会话）"));
        Loc15.Text = Localization.T("卸载模型");
        ToolTipService.SetToolTip(SettingsButton, Localization.T("模型服务设置（Ollama / OpenAI 兼容）"));
        Loc16.Text = Localization.T("模型服务设置");
        Loc17.Text = Localization.T("Ollama 支持真正加载/卸载模型并管理显存；OpenAI 兼容接口适用于 vLLM、LM Studio、llama.cpp server 或云端 API。");
        SettingsOllamaButton.Content = Localization.T("Ollama 本地");
        SettingsOpenAiButton.Content = Localization.T("OpenAI 兼容");
        Loc18.Text = Localization.T("服务地址");
        SettingsProviderHint.Text = Localization.T("例如 http://127.0.0.1:11434；可只填根地址，程序会自动补全 /v1。");
        Loc19.Text = Localization.T("API Key（可选）");
        SettingsApiKeyBox.PlaceholderText = Localization.T("本地服务通常留空；仅保存在本机 settings.json");
        Loc20.Text = Localization.T("附加请求参数（可选 JSON）");
        SettingsExtraBodyBox.PlaceholderText = Localization.T("例：{\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}");
        Loc21.Text = Localization.T("会合并进对话请求体。占位符 __THINK__ 在动态思考时为 true、瞬时动作为 false；很适合 vLLM 上的 Qwen3-VL 等模型。");
        Loc22.Content = Localization.T("取消");
        Loc23.Content = Localization.T("保存并刷新模型");
        PreviewEmptyTitle.Text = Localization.T("选择游戏窗口后开始观察");
        PreviewEmptySubtitle.Text = Localization.T("画面会以 1280×720 · 5 Hz 送入模型");
        PausedTitle.Text = Localization.T("已暂停");
        PausedSubtitle.Text = Localization.T("键鼠已全部释放，画面采集已停止");
        PreviewLiveText.Text = Localization.T("待机");
        PreviewModeText.Text = Localization.T("动态思考");
        PreviewCaptionText.Text = Localization.T("最新画面");
        Loc24.Text = Localization.T("思考与操作");
        LogTurnCountText.Text = Localization.T("0 轮");
        ClearMemoryButton.Content = Localization.T("清空记忆");
        ToolTipService.SetToolTip(ClearMemoryButton, Localization.T("清空最近 24 秒画面、历史思考与日志（运行中不可用）"));
        Loc25.Text = Localization.T("模型思考与操作日志会出现在这里");
        Loc26.Text = Localization.T("加载模型并开始后，每轮规划、置信度、思考预算与动作都会实时显示");
        ScrollBottomButton.Content = Localization.T("↓ 回到底部");
        ComposerBox.PlaceholderText = Localization.T("发送信息给模型（补充目标或纠偏；Enter 发送，可附图片）");
        ToolTipService.SetToolTip(ComposerBox, Localization.T("运行中点击这里会自动暂停；发送后会自动恢复并把指令交给模型。支持点击图片按钮选择文件，或直接 Ctrl+V 粘贴截图"));
        ToolTipService.SetToolTip(ContextRingHost, Localization.T("上下文占用"));
        ToolTipService.SetToolTip(StartButton, Localization.T("开始 / 继续（Ctrl+Enter）"));
        StartButtonText.Text = Localization.T("开始");
        ToolTipService.SetToolTip(PauseButton, Localization.T("暂停并释放全部按键（Ctrl+Shift+P）"));
        Loc27.Text = Localization.T("暂停");
        ToolTipService.SetToolTip(AttachImageButton, Localization.T("添加图片发给模型（也可直接 Ctrl+V 粘贴截图，最多 4 张）"));
        ToolTipService.SetToolTip(SendButton, Localization.T("发送给模型（Enter）"));
        Loc28.Text = Localization.T("提示词");
        Loc29.Text = Localization.T("任务目标");
        Loc30.Text = Localization.T("自动保存");
        Loc31.Text = Localization.T("告诉模型玩什么、目标是什么、有哪些限制。它会在每一轮思考中优先遵守。");
        PromptBox.PlaceholderText = Localization.T("输入给模型的游戏提示词…");
        PromptCountText.Text = Localization.T("0 字");
        Loc32.Text = Localization.T("动作协议自动注入");
        Loc33.Text = Localization.T("追加场景策略");
        Loc34.Content = Localization.T("探索解谜");
        ToolTipService.SetToolTip(Loc34, Localization.T("把探索解谜策略追加到当前提示词"));
        Loc35.Content = Localization.T("动作战斗");
        ToolTipService.SetToolTip(Loc35, Localization.T("把动作战斗策略追加到当前提示词"));
        Loc36.Content = Localization.T("竞速驾驶");
        ToolTipService.SetToolTip(Loc36, Localization.T("把竞速驾驶策略追加到当前提示词"));
        Loc37.Text = Localization.T("点击会把对应策略追加到提示词末尾，不会覆盖你已写的内容。");

        SettingsLanguageLabel.Text = Localization.T("界面语言");
        SettingsModelSectionLabel.Text = Localization.T("模型服务");

        // 设置浮层里已显示的旧语言错误提示直接收起，避免中英文混排。
        if (SettingsErrorText != null && SettingsErrorText.Visibility == Visibility.Visible)
        {
            SettingsErrorText.Text = string.Empty;
            SettingsErrorText.Visibility = Visibility.Collapsed;
        }

        // ---- 语言选择按钮状态 + 动态文案 ----
        UpdateLanguageUi();

        UpdateHeaderStatus();
        UpdateRunUi();
        UpdateFrequencyHints();
        UpdateModeUi();
        UpdateContextUi(_lastUsage);
        UpdateModelUi();
        UpdateModelFlyoutTexts();
        UpdateProcessUi();
        UpdateSendButtonState();
        UpdateSettingsProviderUi();

        var promptText = PromptBox.Text ?? string.Empty;
        PromptCountText.Text = promptText.Length == 0
            ? Localization.T("0 字（将使用默认提示词）")
            : Localization.F("{0} 字", promptText.Length);
        LogTurnCountText.Text = Localization.F("{0} 轮", _turnCount);

        // 打开中的模型列表需要重建，才能让「已加载 / 已选择」等徽标同步切换语言。
        if (ModelFlyout is { IsOpen: true }) BuildModelListPanel();
    }

    private void OnLanguageToggleClick(object sender, RoutedEventArgs e)
    {
        SetUiLanguage(Localization.IsEnglish ? Localization.Chinese : Localization.English);
    }

    private void OnSettingsLanguageZhClick(object sender, RoutedEventArgs e) => SetUiLanguage(Localization.Chinese);

    private void OnSettingsLanguageEnClick(object sender, RoutedEventArgs e) => SetUiLanguage(Localization.English);

    /// <summary>切换界面语言：立即刷新整个界面并写入 settings.json（下次启动保持）。</summary>
    private void SetUiLanguage(string? language)
    {
        var normalized = Localization.Normalize(language);
        if (normalized != Localization.Language)
        {
            Localization.SetLanguage(normalized, notify: false);
            _settings.UiLanguage = normalized;
            SaveSettingsSafe();
            ApplyLanguage();
        }
    }

    private void UpdateLanguageUi()
    {
        if (LanguageButtonText != null) LanguageButtonText.Text = Localization.IsEnglish ? "EN" : "中";
        if (LanguageButton != null) ToolTipService.SetToolTip(LanguageButton, Localization.T("切换界面语言（中文 / English）"));
        if (SettingsLanguageZhButton != null) SettingsLanguageZhButton.Style = ResStyle(Localization.IsEnglish ? "GlassPillButtonStyle" : "PrimaryPillButtonStyle");
        if (SettingsLanguageEnButton != null) SettingsLanguageEnButton.Style = ResStyle(Localization.IsEnglish ? "PrimaryPillButtonStyle" : "GlassPillButtonStyle");
    }

    /// <summary>设置校验错误来自 Core 层的中文文案：按当前语言翻译固定句子与动态前缀。</summary>
    private static string LocalizeSettingError(string message)
    {
        const string jsonPrefix = "附加请求参数不是合法 JSON：";
        if (message.StartsWith(jsonPrefix, StringComparison.Ordinal))
            return Localization.T(jsonPrefix) + message[jsonPrefix.Length..];
        return Localization.T(message);
    }


    // ==================================================================== 浮层兜底关闭

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated) return;
        // 切到其他窗口（例如点击游戏）时收起浮层，避免回到 GameAgent 时设置面板还停在屏幕上。
        try
        {
            if (ProcessFlyout is { IsOpen: true }) ProcessFlyout.Hide();
            if (ModelFlyout is { IsOpen: true }) ModelFlyout.Hide();
            if (SettingsFlyout is { IsOpen: true }) SettingsFlyout.Hide();
        }
        catch
        {
            // 忽略关闭浮层时的瞬时异常。
        }
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            var position = e.GetCurrentPoint(Root).Position;
            DismissFlyoutIfOutside(ProcessFlyout, ProcessPickerButton, position);
            DismissFlyoutIfOutside(ModelFlyout, ModelPickerButton, position);
            DismissFlyoutIfOutside(SettingsFlyout, SettingsButton, position);
        }
        catch
        {
            // 兜底逻辑不阻塞正常点击。
        }
    }

    private void DismissFlyoutIfOutside(FlyoutBase? flyout, FrameworkElement? owner, Point position)
    {
        if (flyout == null || !flyout.IsOpen) return;
        if (owner != null && owner.ActualWidth > 0 && owner.ActualHeight > 0)
        {
            var transform = owner.TransformToVisual(Root);
            var bounds = transform.TransformBounds(new Rect(0, 0, owner.ActualWidth, owner.ActualHeight));
            if (bounds.Contains(new Point(position.X, position.Y))) return;
        }
        flyout.Hide();
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        var hid = false;
        if (ProcessFlyout is { IsOpen: true }) { ProcessFlyout.Hide(); hid = true; }
        if (ModelFlyout is { IsOpen: true }) { ModelFlyout.Hide(); hid = true; }
        if (SettingsFlyout is { IsOpen: true }) { SettingsFlyout.Hide(); hid = true; }
        if (hid) e.Handled = true;
    }

    // ==================================================================== 关闭

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _isClosing = true;
        _saveTimer.Stop();
        _toastTimer.Stop();
        try { _modelOpCts?.Cancel(); } catch { /* ignored */ }
        SaveSettingsSafe();

        var runtime = _runtime;
        _runtime = null;
        if (runtime != null)
        {
            try
            {
                // 运行时内部全部使用 ConfigureAwait(false)，这里同步等待可确保在进程退出前释放所有按下的键。
                runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
                // ignored
            }
        }
        InputInjector.EmergencyReleaseAll();
        _client.Dispose();
    }
}

internal static class ThoughtRecordUiExtensions
{
    /// <summary>瞬时动作卡片上展示每拍输出上限（不是思考预算）。</summary>
    public static string ThinkBudgetOrZero(this ThoughtRecord record) => "≤256 tokens";
}
