# GameAgent 架构说明

这份文档解释 GameAgent 内部怎么做到 **5 Hz 看画面、30 Hz 动键鼠、记住 24 秒画面与几分钟前的思考**，以及为什么这样划分线程与模块。

## 1. 分层

```
┌────────────────────────── GameAgent.App（WinUI 3，Windows 专属）──────────────────────────┐
│  MainWindow (XAML + code-behind)        界面、模型/进程浮层、日志卡片、预览、提示词编辑      │
│  AgentRuntime                          会话生命周期、三段线程、事件回调                      │
│  ScreenFrameCapturer  ImageComposer    窗口客户区 → 1280×720 JPEG；24 秒记忆拼图合成          │
│  InputInjector  GameWindowEnumerator   SendInput 扫描码/相对鼠标；可见窗口枚举；焦点守卫      │
└──────────────────────────────────────────────┬────────────────────────────────────────────┘
                                               │ 引用
┌────────────────────────── GameAgent.Core（net8.0，平台无关，全部可单测）──────────────────┐
│  Models      AgentSettings · Actions(ActionPlan/PlanLimits) · KeyCatalog · ContextUsage ·  │
│              Chat(ChatRequest/ChatResult) · Records(FrameRecord/GameProcessInfo/...)        │
│  Memory      FrameRingBuffer（24 s 帧 + 拼图采样） · ThoughtJournal（15 min 思考日志）       │
│  Planning    TokenEstimator · PromptBuilder · ThinkingBudgetPolicy · ActionPlanParser       │
│  Execution   ActionPlanExecutor · SessionClock · AsyncGate · CoalescingSignal              │
│  Providers   ModelClient（Ollama / OpenAI 兼容） · ProviderEndpoints                        │
│  Settings    SettingsStore（%LOCALAPPDATA%\GameAgent\settings.json）                        │
└───────────────────────────────────────────────────────────────────────────────────────────┘
```

核心原则：**凡是"算什么"的逻辑都在 Core**（预算、采样、解析、插值、请求格式），App 只负责"怎么拿到/怎么发出去"（GDI 截图、`SendInput`、XAML）。所以 Core 有 83 个单元测试且能在 Linux 上跑。

---

## 2. 三段线程模型（AgentRuntime）

一个会话（一次"开始 → 暂停/停止"）启动三个长生命周期循环，共享一个 `SessionClock` 和一个暂停闸门：

```
SessionClock ── 逻辑毫秒（暂停时冻结）──┬──────────────┬──────────────┐
                                        ▼              ▼              ▼
                           ┌────────────────┐  ┌────────────────┐  ┌────────────────┐
                           │ 采集循环        │  │ 规划循环        │  │ 执行循环        │
                           │ ObserveHz(5Hz) │  │ 事件驱动        │  │ ActionHz(30Hz) │
                           └───────┬────────┘  └───────┬────────┘  └───────┬────────┘
                                   │ 帧                 │ ChatRequest      │ InputEvent × N
                                   ▼                    ▼                  ▼
                         FrameRingBuffer          ModelClient          InputInjector
                         + 每轮截取快照            (至多 1 个在途)        (plan 时间戳推进)
                                   │                    │                  ▲
                                   └── 画面/拼图 ──► PromptBuilder ──► ActionPlanParser
                                                         ▲                  │
                                                  ThoughtJournal ◄── 成功计划/失败片段
```

### 2.1 逻辑时间与暂停

- `SessionClock.NowMs` 只在 `Running` 时前进；暂停期间冻结。所有记忆、日志、计划、延迟统计都用逻辑时间，所以**暂停一小时再继续，24 秒画面记忆和"3 分钟前的思考"不会过期**。
- `AsyncGate` 关闭时三个循环都在 `WaitAsync` 上等待；`CoalescingSignal` 把多次唤醒合并成一次，避免无意义的重复规划。

### 2.2 采集循环

`ScreenFrameCapturer` 每 `1000 / ObserveHz` 毫秒读取目标窗口客户区在屏幕上的像素（GDI `CopyFromScreen`），等比缩放并补边（`ImageComposer`）到 **1280×720**，编码为 JPEG（质量 85）。位图、画布复用，不产生每帧的新分配。

- 采集到帧后写入 `FrameRingBuffer`（容量 240 帧，按逻辑时间淘汰超过 24 s 的帧），并把最新帧通过 `FrameCaptured` 回调送到预览窗；
- 采集只做"看"，不依赖模型；预览窗里看到的和送给模型的是同一张 JPEG；
- 目标窗口最小化或被遮挡时读到的是屏幕上的真实像素，和玩家看到的画面一致。

### 2.3 规划循环

- **最多一个在途请求**：通过条件信号 + 版本号（generation）保证同一时刻只有一个 `ChatRequest`，会话停止/重启时版本号自增，晚到的旧响应会被丢弃；
- **预判式发起（preemption / lookahead）**：`ThinkingBudgetPolicy` 用上一轮延迟的 EWMA 预测本轮延迟，得出 `RecommendedLookaheadMs`。当当前计划的剩余时间小于 lookahead，或计划为空、或用户发来新指令（`_forceReplan`）时发起下一轮规划；
- 新计划到达时：
  - 若执行器空闲 → 立即装载（`LoadPlan`）；
  - 若旧计划仍在执行 → 放入 `_queuedPlan`，等旧计划自然结束后由执行循环无缝合入（存在待入队计划时不发起新的请求，天然保证顺序与背压）；
  - 会话停止、暂停、切换模式或用户发来新指令时清空 `_queuedPlan`；执行器被中断/替换时会先释放被中断计划按住的键。
- 每轮流程：`CaptureSnapshot(6, 24_000)` 采样 6 帧 → 合成 2×3 拼图 → `PromptBuilder.Build` 估算 token 并排版 → 写入 `ThoughtJournal` 记录 → `ModelClient.ChatAsync` → `ActionPlanParser.Parse` → 成功则记 `RecordSuccess(confidence)`，失败则 `RecordParseFailure()` 并把解析器给出的中文错误 + 模型原始片段放到下一轮提示词的【上一轮输出无效】里重试。

### 2.4 执行循环

`ActionPlanExecutor` 把 `ActionPlan.Steps` 展开为带时间戳的事件计划：

- `key_down` / `key_up` / `tap` / `click` / `scroll` / `wait` / `release_all` 在各自起始时刻发出一次；
- `move` 在 `duration_ms` 内按执行节拍**线性插值**为多次 `dx/dy` 位移（处理余数，确保总和精确）；
- 执行循环按绝对节拍运行：`next = max(now, last + 1000/ActionHz)`，若因为调度晚了超过 1.6 ms 就直接对齐当前时间而不补发积压事件（避免按键洪泛）；
- **每个事件发出前都检查 `InputInjector.IsGameWindowForeground`**；焦点丢失 → 释放全部按键 → `StateChanged(Paused, automatic: true)`；
- 计划执行完毕、被替换、被中断或暂停时，执行器通过 `InputInjector` 自动释放所有仍处于按下状态的键/鼠标键。

### 2.5 输入注入

- 键盘：`MapVirtualKeyW(vk, MAPVK_VK_TO_VSC_EX)` 得到扫描码，扩展键（方向键、Insert/Delete/Home/End/PageUp/PageDown 等）附加 `KEYEVENTF_EXTENDEDKEY`，用 `SendInput` 以 `KEYEVENTF_SCANCODE` 发送（对 DirectInput 游戏最兼容）；
- 鼠标：`move` 发送相对位移（`MOUSEEVENTF_MOVE`，不走绝对坐标，避免指针边界问题）；`click` 支持左/右/中键；`scroll` 发送 `MOUSEEVENTF_WHEEL`；
- 注入器维护"当前按下的 VK 集合"与"当前按下的鼠标键集合"，`ReleaseAll()` 只释放集合里的键，`EmergencyReleaseAll()` 供异常/关闭路径兜底。

### 2.6 焦点守卫与窗口激活

- `TryActivateWindow`：`ShowWindow(SW_RESTORE)`（若最小化）+ `AttachThreadInput` + `SetForegroundWindow` + 短暂等待焦点切换，再确认前台窗口确实属于目标进程；
- 运行中焦点丢失自动暂停是硬约束：宁可停，也不把键鼠发给别的窗口（包括聊天窗口）。

---

## 3. 记忆系统

### 3.1 24 秒画面记忆（FrameRingBuffer）

- 环形缓冲按逻辑时间戳保存最近 24 秒画面，容量 240 帧（5 Hz 时正好 24 秒；提高观察频率不会撑爆内存，超过容量会丢弃最老的帧）；
- 每轮规划调用 `CaptureSnapshot(6, 24_000)`：
  - 在 `[now-24s, now)` 窗口里等距取 6 个目标时刻（约 -24/-20/-16/-12/-8/-4 s，实际取整为窗口内时间正序的 6 个点）；
  - 每个目标时刻取**最近的**已有帧（不重复使用同一帧，且排除最新的当前帧）；
  - 返回按时间升序的 `SampledFrame(Frame, OffsetMs)`，`OffsetMs` 是相对现在的负偏移；
- `ImageComposer` 把它们拼成 384×216/格 的 2×3 拼图（总尺寸 1152×648 以内），每格左上角画时间标签（如 `-24s`、`-19.8s`），并以一张单独图像（约 900 tokens 估价）随当前帧一起发送；
- 只有 Adaptive 模式使用拼图；Instant 模式不截快照、不发拼图。

### 3.2 15 分钟思考记忆（ThoughtJournal）

- 每条 `ThoughtRecord`：逻辑时间、轮次、模式、档位、`think`、`memory`（模型自报的一句话进度）、置信度、动作摘要、解析是否成功、延迟、原始片段、思考预算；
- 只把解析成功的轮次写入日志（`Add` 内部过滤 `ParseOk`），保留窗口 15 分钟、容量 400 条；Adaptive 与 Instant 都会记录，但 Instant 不生成历史段落；
- 每轮 `SelectMemories(nowMs, maxRecent: 2, maxOld: 3)`：
  - `Recent`：最后 2 条记录，原样放进【最近思考】；
  - `Old`：30 秒–5 分钟前（不含 Recent）的记录里均匀抽样最多 3 条，用来回答"几分钟前我在干什么"；
  - `LatestMemoryAnchor`：5 分钟内最近一条非空 `memory`，作为【关键记忆】锚点，用于检查当前计划是否偏离目标。

### 3.3 上下文预算（TokenEstimator + PromptBuilder）

- `TokenEstimator`：中文约 0.95 token/字，ASCII 约 0.28 token/字符，空格/换行更低；当前帧约 1100 tokens，记忆拼图约 900 tokens；
- 窗口大小取 `min(设置里的上下文长度, 服务端返回的窗口)`；输入预算 = `窗口 - MaxTokens - 360 - 系统 - 任务 - 视觉 - 指令 - 错误 - 40`；
- 用户补充指令与【上一轮输出无效】先预留，随后各类记忆按固定优先级填充，放不下就整段放弃（不输出省略标记，避免浪费 token）：
  1. 关键记忆（`LatestMemoryAnchor`，最多 170 tokens）
  2. 最近思考（最后 2 条，每条最多 200 tokens 思考 + 动作摘要，预算不足时逐级压缩）
  3. 最近动作（最近 2 轮的动作摘要，每条最多 54 tokens）
  4. 数分钟前的思考摘录（最多 3 条，每条思考最多 120 tokens、动作摘要最多 26 tokens）
  5. 记忆拼图：剩余记忆预算 `< 500` tokens 时最先被舍弃，只发当前帧
- 生成的 `ContextUsage` 回传给界面，底部圆环显示 `已用 / 窗口`，Tooltip 拆分"系统 / 任务 / 视觉 / 记忆 / 输出预留"。

---

## 4. 思考预算策略（ThinkingBudgetPolicy）

```
Adaptive:
  首轮 / 模式切换 / 解析失败 / 置信度<0.60 / 距上次 High ≥25s  → High    896
  否则稳定轮数 ≥6                                            → Minimal  96
  否则稳定轮数 ≥3                                            → Low     160
  否则                                                       → Medium  384
Instant:
  永远 Off 0，MaxTokens=384，AllowReasoning=false
输出预留: 640 tokens（JSON 计划本身，与思考预算分开）
解析失败重试: 每次追加 256 tokens（上限 768），避免同一上限反复截断
```

- `RecordSuccess(confidence)`：`confidence ≥ 0.72` 时稳定轮数 +1，否则清零；`RecordParseFailure()` 把上次置信度记 0，下一轮必然是 High；
- `BeginTurn` 返回 `ThinkingDecision(Turn, Mode, Tier, ThinkingBudgetTokens, MaxTokens, Reason, RecommendedLookaheadMs, PlanMaxMs, Limits)`，其中 `Reason` 是给日志看的中文说明（例如"上轮置信度偏低（0.45），提高思考深度"）；
- `RecommendedLookaheadMs`：Adaptive `clamp(1.1 × 延迟EWMA, 120, 900)`，Instant `clamp(1.05 × 延迟EWMA, 100, 420)`；
- 这些值与 `__BUDGET__`、`chat_template_kwargs.enable_thinking`（`__THINK__`）一起进入请求体，让 vLLM 上的混合思考模型真正按预算开关思考。

---

## 5. 动作解析与校验（ActionPlanParser）

- 容错输入：代码块 ```` ```json ````、前后解释文字、内联的 think 块（未闭合会报错并提示）、`reasoning_content` 字段、字符串形式的数字（`"duration_ms": "160"`）、常见别名（`press`/`keypress`→`tap`、`release`→`key_up`、`look`/`mouse_move`→`move`、`delay`→`wait`、`arrowup`→`Up`、`control`→`Ctrl` 等）；
- 提取第一个括号平衡的 JSON 对象（跳过字符串内的括号），保证不会被思考文本里的 `{}` 干扰；
- 校验：必须是对象、`actions` 必须是数组、步数与总时长不超过 `PlanLimits.For(mode)`、未知 `op` 报错、缺必填参数报错、按键名必须在 `KeyCatalog` 中（错误里附上支持的键列表摘要）；
- 钳制：单步 `hold_ms`、`duration_ms`、`dx/dy`、`wait` 都按模式上限裁剪到合法范围，不因为超范围直接失败（只有总步数/总时长超限才失败）；
- 结果 `PlanParseResult(Plan, Error, ExtractedJson, Think, Reasoning, CleanedContent)`；失败时 `Plan == null`，`Error` 是中文原因，调用方把 `CleanedContent/Reasoning` 截断进下一轮错误提示。

---

## 6. 模型客户端（ModelClient）

| 提供方 | 列表 | 加载 | 卸载 | 对话 |
| --- | --- | --- | --- | --- |
| Ollama | `GET /api/tags` | `POST /api/generate`（`model`, `keep_alive:"30m"`, `stream:false`, 空 prompt）→ 再 `GET /api/ps` 读 `size_vram` | `POST /api/generate`（`keep_alive: 0`） | `POST /v1/chat/completions` |
| OpenAI 兼容 | `GET {root}/v1/models` | 发一次 `max_tokens: 1` 的最小对话校验模型名与连通性 | 本地解除绑定 | `POST {root}/v1/chat/completions` |

- `ProviderEndpoints` 统一处理地址归一化：用户只填根地址（`http://host:8000`）时自动补 `/v1`；已带 `/v1` 保持不变；
- 请求体：`messages`（文本 + `image_url: data:image/jpeg;base64,...`）、`max_tokens`、`temperature`、`top_p`，`"附加请求参数"` 里的 JSON 对象深合并进去（占位符 `__THINK__` / `__BUDGET__` 按模式与预算替换；不是对象则直接报"附加请求参数必须是一个 JSON 对象"）；
- 响应解析：取 `choices[0].message.content`、`reasoning_content` / `reasoning`（独立思考字段）、`finish_reason`、`usage.prompt_tokens/completion_tokens`、实测延迟；
- 错误：所有 HTTP/网络/反序列化错误包装为 `ModelClientException(StatusCode, 中文消息)`；运行中遇到 400/401/403/404 或"附加请求参数"错误视为致命错误，直接暂停会话并提示用户检查设置；其余请求错误退避后重试，连续 3 次失败自动暂停并说明原因；解析失败不消耗待发指令，退避 500 ms 后用最新画面重试（下一轮预算自动升到"深度"并附带错误原因）。

---

## 7. 设置持久化（SettingsStore）

`%LOCALAPPDATA%\GameAgent\settings.json`，`AgentSettings` 字段：`ObserveHz`、`ActionHz`、`ContextLengthK`、`Mode`、`GamePrompt`、`Provider`、`BaseUrl`、`ApiKey`、`ExtraBodyJson`、`SelectedModel`、`Temperature`、`LastProcessKey`（上次选择的进程 `Key`）。写入时用临时文件 + 替换，`Normalize()` 在每次加载/修改后钳制所有范围并回填默认值。

---

## 8. 测试覆盖（tests/GameAgent.Core.Tests）

| 文件 | 覆盖 |
| --- | --- |
| `MemoryTests.cs` | 环形缓冲时间窗口/容量淘汰、快照等距采样与排除当前帧、拼图偏移、思考日志保留期与抽样、记忆锚点 |
| `PlanningExecutionTests.cs` | 预算策略档位切换、lookahead、解析器容错/钳制/错误提示、执行器时间戳推进、移动插值总和、按键自动释放 |
| `PolicyPromptTests.cs` | 提示词构建在各预算压力下的取舍优先级、模式差异、用户指令注入、上下文用量拆分 |
| `ModelClientTests.cs` / `ModelClientBehaviorTests.cs` | 端点归一化、请求体合并与占位符、响应解析、错误包装（本地 `HttpMessageHandler` 桩） |
| `UtilitiesTests.cs` | 设置归一化、按键目录、token 估算、动作摘要格式化、上下文档位 |

App 侧（截图、注入、XAML）无法在无 Windows 的环境下运行；仓库在 Linux 上使用 WindowsAppSDK 引用程序集对 App 的全部 C# 文件做了编译类型检查，并用 WinUI 元数据核对了 XAML 中引用的每个属性与事件。
