using System.Globalization;

namespace GameAgent.App.Services;

/// <summary>
/// 界面文案本地化（简体中文 / English）。
/// 以中文原文为键查英文译文：当前为中文或尚无译文时原样返回中文（便于逐条补充翻译）；
/// 含占位符的文案用 <see cref="F"/> 传入参数，占位符写成 {0}、{1}…（与界面中英文语序可不同）。
/// 界面语言保存在 settings.json 的 uiLanguage 字段，默认 zh-CN。
/// </summary>
public static class Localization
{
    public const string Chinese = "zh-CN";
    public const string English = "en-US";

    private static readonly Dictionary<string, string> EnglishTable = new(StringComparer.Ordinal)
    {
        ["{0} 字"] = "{0} chars",
        ["正在加载模型…"] = "Loading model…",
        ["正在卸载模型…"] = "Unloading model…",
        ["运行中"] = "Running",
        ["已自动暂停"] = "Auto-paused",
        ["已暂停"] = "Paused",
        ["模型已就绪"] = "Model ready",
        ["待机"] = "Idle",
        ["继续"] = "Resume",
        ["开始"] = "Start",
        ["键鼠已释放；发送指令或点击「继续」可恢复"] = "Input released; send a note or click Resume to continue",
        ["键鼠已全部释放，画面采集已停止"] = "All input released; screen capture stopped",
        ["实时"] = "Live",
        ["观察中"] = "Observing",
        ["预览"] = "Preview",
        ["选择游戏窗口后开始观察"] = "Pick a game window to start observing",
        ["画面会以 1280×720 · {0} Hz 送入模型"] = "Frames are sent at 1280×720 · {0} Hz",
        ["窗口已就绪，等待加载模型"] = "Window ready — load a model to continue",
        ["已就绪，点击「开始」进入游戏"] = "Ready — click Start to enter the game",
        ["{0} · 画面以 1280×720 · {1} Hz 送入模型"] = "{0} · frames at 1280×720 · {1} Hz",
        ["0.5–10 Hz · 每 {0:0.#} 毫秒读取一帧 1280×720 画面"] = "0.5–10 Hz · one 1280×720 frame every {0:0.#} ms",
        ["5–60 Hz · 每 {0:0.#} 毫秒执行一拍键鼠动作"] = "5–60 Hz · one input tick every {0:0.#} ms",
        ["先思考再行动 · 动态分配思考深度\n附带 24 秒记忆拼图与长程思考，适合探索与解谜"] = "Think first, then act · adaptive thinking depth\nAdds a 24 s memory sheet and long-range thinking; best for exploration and puzzles",
        ["跳过思考 · 直接输出短动作\n只带当前画面，最低延迟，适合反应与操作"] = "Skip thinking · output short actions directly\nCurrent frame only, lowest latency; best for fast reactions",
        ["动态思考 · Adaptive"] = "Adaptive Thinking",
        ["瞬时动作 · Instant"] = "Instant Action",
        ["上下文占用：尚无数据（发起模型请求后显示）"] = "Context usage: no data yet (shown after a model request)",
        ["估算"] = "estimated",
        ["服务端返回"] = "from server",
        ["上下文占用 {0}%（{1}）\n输入 {2} / 窗口 {3} tokens\n"] = "Context usage {0}% ({1})\nInput {2} / window {3} tokens\n",
        ["系统 {0} · 任务 {1} · 视觉 {2} · 记忆 {3} · 输出预留 {4}"] = "System {0} · Task {1} · Vision {2} · Memory {3} · Output reserve {4}",
        ["正在加载 {0} …"] = "Loading {0} …",
        ["选择要加载的模型"] = "Choose a model to load",
        ["加载中…"] = "Loading…",
        ["加载模型"] = "Load Model",
        ["Ollama 本地"] = "Ollama (local)",
        ["OpenAI 兼容"] = "OpenAI-compatible",
        ["提示：先在终端执行 ollama pull qwen2.5vl:7b 等命令拉取视觉模型；加载后会驻留显存约 30 分钟，卸载按钮可立即释放。"] = "Tip: pull a vision model first, e.g. ollama pull qwen2.5vl:7b. A loaded model stays in VRAM for about 30 minutes; Unload releases it immediately.",
        ["提示：OpenAI 兼容服务的「加载」会做一次最小对话校验连通性与模型名；「卸载」只解除本程序的绑定，不会关闭远端模型。"] = "Tip: for OpenAI-compatible services, Load runs one minimal chat request to verify connectivity and the model name; Unload only detaches this app and does not stop the remote model.",
        ["选择要加载的模型（Ctrl+L）"] = "Choose a model to load (Ctrl+L)",
        ["已加载：{0}（Ctrl+L 更换模型）"] = "Loaded: {0} (Ctrl+L to switch)",
        ["正在读取模型列表…"] = "Fetching model list…",
        ["无法连接 Ollama："] = "Cannot connect to Ollama: ",
        ["无法读取模型列表："] = "Cannot fetch model list: ",
        ["没有发现已安装的模型。请先执行 ollama pull qwen2.5vl:7b 等命令，再点右上角刷新。"] = "No installed models found. Run ollama pull qwen2.5vl:7b (or similar) first, then refresh.",
        ["服务返回了空模型列表；请确认服务端已加载模型，或检查服务地址。"] = "The service returned an empty model list. Make sure a model is loaded, or check the service URL.",
        ["发现 {0} 个模型 · 点击选择，再点上方「加载模型」载入"] = "{0} models found · click to select, then click Load Model above",
        ["选择游戏进程"] = "Choose a game process",
        ["未选择窗口"] = "No window selected",
        ["{0}×{1} 客户区 · PID {2}"] = "{0}×{1} client area · PID {2}",
        ["操作失败："] = "Operation failed: ",
        ["未知错误"] = "Unknown error",
        ["0 字（将使用默认提示词）"] = "0 chars (default prompt will be used)",
        ["这条策略已经在提示词里了。"] = "This strategy is already in the prompt.",
        ["已追加到提示词末尾，不会覆盖你原来的内容。"] = "Appended to the end of the prompt; your existing text is untouched.",
        ["观察频率需为 {0}–{1} 之间的数字，已恢复为 {2} Hz。"] = "Observation rate must be a number between {0} and {1}; restored to {2} Hz.",
        ["键鼠操作频率需为 {0}–{1} 之间的整数，已恢复为 {2} Hz。"] = "Input rate must be an integer between {0} and {1}; restored to {2} Hz.",
        ["预算 {0}K · 占满前优先保留任务、关键记忆与最近思考"] = "Budget {0}K · keeps task, key memories and recent thoughts first",
        ["已切换到「{0}」模式，下一轮规划立即生效。"] = "Switched to “{0}” mode; takes effect on the next planning round.",
        ["已切换到「{0}」，正在用新策略重新规划。"] = "Switched to “{0}”; replanning with the new strategy.",
        ["请先选择并加载模型，再开始游戏。"] = "Choose and load a model before starting.",
        ["请先选择要控制的游戏进程。"] = "Choose a game process first.",
        ["最多附带 {0} 张图片，请先移除一张再添加。"] = "Up to {0} images can be attached; remove one first.",
        ["最多附带 {0} 张图片，其余图片已忽略。"] = "Up to {0} images can be attached; the rest were ignored.",
        ["图片「{0}」超过 {1} MB，已跳过。"] = "Image “{0}” exceeds {1} MB and was skipped.",
        ["无法读取图片「{0}」：{1}"] = "Cannot read image “{0}”: {1}",
        ["最多附带 {0} 张图片，请先移除一张再粘贴。"] = "Up to {0} images can be attached; remove one before pasting.",
        ["剪贴板图片超过 {0} MB，未添加。"] = "Clipboard image exceeds {0} MB and was not added.",
        ["剪贴板图片"] = "Clipboard image",
        ["粘贴图片失败："] = "Paste image failed: ",
        ["移除这张图片"] = "Remove this image",
        ["请先选择并加载模型，再发送指令。"] = "Choose and load a model before sending a note.",
        ["已记录这条指令；点击「开始」后它会随第一轮请求发给模型。"] = "Note saved; it will be sent with the first request after you click Start.",
        ["已把补充指令交给模型，正在中止旧动作并重新规划。"] = "Note sent to the model; aborting the old actions and replanning.",
        ["已发送补充指令，正在把焦点切回游戏并继续运行…"] = "Note sent; switching focus back to the game and resuming…",
        ["指令已排队，但游戏窗口未能切回前台；请点击「继续」重试。"] = "Note queued, but the game window could not be brought to the foreground; click Resume to retry.",
        ["指令已排队，点击「继续」后会连同最新画面一起发给模型。"] = "Note queued; it will be sent to the model with the latest frame after you click Resume.",
        ["最新画面 · 捕获 {0:0} ms · {1:HH:mm:ss}"] = "Latest frame · captured in {0:0} ms · {1:HH:mm:ss}",
        ["已暂停，全部按键与鼠标键已释放。"] = "Paused; all keys and mouse buttons released.",
        ["已暂停，键鼠已释放。"] = "Paused; input released.",
        ["{0} 轮"] = "{0} turns",
        ["0 轮"] = "0 turns",
        ["已清空最近 24 秒画面、历史思考、预算状态与待发指令。"] = "Cleared the last 24 s of frames, thought history, budget state and queued notes.",
        ["记忆与日志已清空，下一次开始会从全新状态规划。"] = "Memory and log cleared; the next run will start fresh.",
        ["没有发现可控制的游戏窗口。请先启动游戏，并避免最小化。"] = "No playable game windows found. Start the game first and keep it unminimized.",
        ["正在读取窗口列表…"] = "Reading window list…",
        ["读取窗口列表失败："] = "Failed to read window list: ",
        ["没有发现可控制的游戏窗口。\n请先启动游戏（推荐无边框窗口或窗口化全屏），且不要最小化；然后点击右上角刷新。"] = "No playable game windows found.\nStart the game first (borderless window or windowed fullscreen recommended), keep it unminimized, then click refresh.",
        ["仅显示前 {0} 个窗口（共 {1} 个）。"] = "Showing the first {0} windows (of {1}).",
        ["已切换到「{0}」，上一局会话的画面、思考与日志已清空。"] = "Switched to “{0}”; the previous session’s frames, thoughts and log were cleared.",
        ["已选择「{0}」（{1}×{2}）。加载模型后即可开始。"] = "Selected “{0}” ({1}×{2}). Load a model to start.",
        ["已选择 {0}"] = "Selected {0}",
        ["读取模型列表失败，请检查服务地址或模型服务是否启动。"] = "Failed to read the model list; check the service URL or whether the service is running.",
        ["无法获取模型列表。\n• Ollama：确认已运行 ollama serve，并至少拉取一个视觉模型，例如：ollama pull qwen2.5vl:7b\n• OpenAI 兼容：确认服务地址与 API Key，然后点右上角刷新。\n\n错误信息："] = "Could not fetch the model list.\n• Ollama: make sure ollama serve is running and at least one vision model is pulled, e.g. ollama pull qwen2.5vl:7b\n• OpenAI-compatible: check the service URL and API key, then refresh.\n\nError: ",
        ["还没有可用模型。在终端执行：\n  ollama pull qwen2.5vl:7b\n（或其他支持图像输入的模型），然后点右上角刷新。"] = "No models available yet. Run:\n  ollama pull qwen2.5vl:7b\n(or another vision-capable model) in a terminal, then refresh.",
        ["服务返回了空列表。请确认模型已加载，然后点右上角刷新。"] = "The service returned an empty list. Make sure a model is loaded, then refresh.",
        ["已加载"] = "Loaded",
        ["已选择"] = "Selected",
        ["更换模型：{0}"] = "Model changed: {0}",
        ["更换模型时自动卸载 {0} 失败：{1}。旧模型可能仍占用显存，可稍后重试。"] = "Auto-unloading {0} while switching models failed: {1}. The old model may still hold VRAM; try again later.",
        ["已选择 {0}，点击「加载模型」载入。"] = "Selected {0}; click Load Model to load it.",
        ["已切换为 {0}，点击「加载模型」后生效。"] = "Switched to {0}; click Load Model to apply.",
        ["请先选择要加载的模型，再点击「加载模型」。"] = "Choose a model to load first, then click Load Model.",
        ["{0} 已经加载好了，可以直接开始。"] = "{0} is already loaded; you can start now.",
        ["正在加载模型 {0} …（首次载入可能需要几十秒）"] = "Loading model {0} … (the first load may take a few dozen seconds)",
        ["模型 {0} 已就绪：{1}"] = "Model {0} ready: {1}",
        ["模型加载已取消。"] = "Model load cancelled.",
        ["加载模型 {0} 失败：{1}"] = "Failed to load model {0}: {1}",
        ["加载模型失败："] = "Failed to load model: ",
        ["当前没有已加载的模型。"] = "No model is currently loaded.",
        ["正在卸载模型 {0} …"] = "Unloading model {0} …",
        ["正在卸载 {0} …"] = "Unloading {0} …",
        ["模型卸载已取消。"] = "Model unload cancelled.",
        ["卸载模型 {0} 失败：{1}"] = "Failed to unload model {0}: {1}",
        ["卸载模型失败："] = "Failed to unload model: ",
        ["默认 http://127.0.0.1:11434。也可以只填根地址，程序会自动补全 /v1/chat/completions 与 /api/*。"] = "Default http://127.0.0.1:11434. You can enter just the root URL; /v1/chat/completions and /api/* are appended automatically.",
        ["例如 http://127.0.0.1:8000/v1 或 https://api.example.com/v1；只填根地址时会自动补 /v1。"] = "e.g. http://127.0.0.1:8000/v1 or https://api.example.com/v1; a bare root URL gets /v1 appended automatically.",
        ["模型正在加载或卸载，请等它完成后再保存设置。"] = "A model is loading or unloading; wait for it to finish before saving settings.",
        ["模型服务已更改：已自动卸载旧服务上的 {0}。"] = "Model service changed: auto-unloaded {0} from the old service.",
        ["模型服务已更改；旧模型 {0} 自动卸载未成功（{1}），它可能仍在旧服务中占用显存。"] = "Model service changed; auto-unloading the old model {0} failed ({1}). It may still hold VRAM on the old service.",
        ["模型服务已更新，正在刷新模型列表…"] = "Model service updated; refreshing the model list…",
        ["模型服务已更新。请选择并加载模型。"] = "Model service updated. Choose and load a model.",
        ["附加参数已更新。"] = "Extra request body updated.",
        ["模型服务设置已保存。"] = "Model service settings saved.",
        ["输出无效 · 自动重试"] = "Invalid output · retrying",
        ["瞬时动作"] = "Instant Action",
        ["本拍输出 {0} "] = "Tick output {0} ",
        ["深度思考"] = "Deep thinking",
        ["标准思考"] = "Standard thinking",
        ["轻量思考"] = "Light thinking",
        ["极简思考"] = "Minimal thinking",
        ["动态思考"] = "Adaptive Thinking",
        ["预算 {0}"] = "Budget {0}",
        ["置信度 {0:0.00}"] = "Confidence {0:0.00}",
        ["第 {0} 轮 · {1:0} ms"] = "Turn {0} · {1:0} ms",
        ["第 {0} 轮 · 无效输出 · {1:0} ms"] = "Turn {0} · invalid output · {1:0} ms",
        ["模型输出无法解析为合法动作计划。"] = "The model output could not be parsed into a valid action plan.",
        ["原始输出片段："] = "Raw output snippet: ",
        ["（本轮未返回思考内容，直接给出了动作）"] = "(No thinking returned this turn; actions were given directly)",
        ["记忆锚点 · "] = "Memory anchor · ",
        ["动作"] = "Actions",
        ["观察等待 · 第 {0} 轮未安排键鼠输入"] = "Observe & wait · no input scheduled for turn {0}",
        ["执行计划 #{0} · {1} 步 · {2} ms"] = "Plan #{0} · {1} steps · {2} ms",
        ["你 · {0:HH:mm:ss}"] = "You · {0:HH:mm:ss}",
        ["发送了 {0} 张图片"] = "Sent {0} image(s)",
        ["无法将游戏窗口切换到前台，已取消本次开始。请确认游戏窗口没有最小化，然后重试。"] = "Could not bring the game window to the foreground; start cancelled. Make sure the window is not minimized, then try again.",
        ["游戏窗口没有保持在前台，已取消本次开始。请先点击游戏窗口再回到 GameAgent 点击「开始」。"] = "The game window did not stay in the foreground; start cancelled. Click the game window, then come back to GameAgent and click Start.",
        ["后台循环异常退出："] = "Background loop exited with an error: ",
        ["游戏窗口已关闭，已自动暂停。"] = "The game window was closed; auto-paused.",
        ["游戏窗口已最小化，暂时无法采集画面。恢复窗口后会继续。"] = "Game window is minimized; capture is paused. It will resume when the window is restored.",
        ["画面捕获失败："] = "Screen capture failed: ",
        ["开始观察「{0}」，以 {1:0.#} Hz 读取 1280×720 画面。"] = "Observing “{0}” at {1:0.#} Hz (1280×720).",
        ["画面采集线程异常，已自动暂停："] = "Capture thread error; auto-paused: ",
        ["（finish_reason=length，输出可能被截断）"] = " (finish_reason=length; output may be truncated)",
        ["模型请求失败："] = "Model request failed: ",
        ["模型服务配置、鉴权或模型名异常，已自动暂停："] = "Model service configuration, auth or model name error; auto-paused: ",
        ["模型连续 3 次请求失败，已自动暂停："] = "Model request failed 3 times in a row; auto-paused: ",
        ["模型请求被意外取消，将在稍后重试。"] = "Model request was cancelled unexpectedly; will retry shortly.",
        ["规划流程异常："] = "Planning error: ",
        ["规划线程异常，已自动暂停："] = "Planning thread error; auto-paused: ",
        ["游戏窗口失去焦点，已自动暂停并释放按键。点击「继续」或发送指令可恢复。"] = "The game window lost focus; auto-paused and input released. Click Resume or send a note to continue.",
        ["动作执行异常："] = "Action execution error: ",
        ["键鼠注入失败，已自动暂停。"] = "Input injection failed; auto-paused.",
        ["动作线程异常，已自动暂停："] = "Action thread error; auto-paused: ",
        ["(空响应)"] = "(empty response)",
        ["游戏窗口已关闭。"] = "The game window was closed.",
        ["游戏窗口已最小化，无法读取画面。"] = "The game window is minimized; cannot capture frames.",
        ["无法读取游戏窗口的客户区尺寸。"] = "Cannot read the game window client area size.",
        ["无法定位游戏窗口在屏幕上的位置。"] = "Cannot locate the game window on screen.",
        ["屏幕捕获失败：游戏窗口可能部分移出屏幕、被独占全屏覆盖或启用了受保护内容。建议使用无边框窗口模式。"] = "Screen capture failed: the game window may be partially off-screen, covered by exclusive fullscreen, or showing protected content. Borderless window mode is recommended.",
        ["图片数据为空。"] = "Image data is empty.",
        ["图片超过 {0} MB 上限。"] = "Image exceeds the {0} MB limit.",
        ["图片尺寸无效。"] = "Invalid image dimensions.",
        ["SendInput 仅被系统接受 {0}/{1} 个事件（Win32 错误 {2}）。"] = "The system accepted only {0}/{1} SendInput events (Win32 error {2}).",
        ["如果游戏以管理员身份运行，请同样以管理员身份运行 GameAgent；部分带反作弊保护的在线游戏也会拦截模拟输入。"] = "If the game runs as administrator, run GameAgent as administrator too; some online games with anti-cheat also block simulated input.",
        ["未知输入事件类型 {0}。"] = "Unknown input event type {0}.",
        ["通用游戏智能体"] = "Universal Game Agent",
        ["选择控制的游戏进程"] = "Game process to control",
        ["选择要让智能体游玩的游戏窗口"] = "Pick the game window the agent should play",
        ["选择游戏窗口"] = "Choose a game window",
        ["只列出可见、未最小化且有标题的桌面窗口"] = "Lists visible, non-minimized desktop windows with a title",
        ["刷新窗口列表"] = "Refresh window list",
        ["模型观察的频率"] = "Observation rate",
        ["0.5–10 Hz，默认 5 Hz"] = "0.5–10 Hz, default 5 Hz",
        ["0.5–10 Hz · 每 0.2 秒读取一帧 1280×720 画面"] = "0.5–10 Hz · one 1280×720 frame every 0.2 s",
        ["键鼠操作频率"] = "Input rate",
        ["5–60 Hz，默认 30 Hz"] = "5–60 Hz, default 30 Hz",
        ["5–60 Hz · 每 33 毫秒执行一拍键鼠动作"] = "5–60 Hz · one input tick every 33 ms",
        ["模型上下文长度"] = "Context length",
        ["上下文预算 8K–256K，步进 8K"] = "Context budget 8K–256K, step 8K",
        ["上下文占满前优先保留任务、关键记忆与最近思考"] = "Keeps task, key memories and recent thoughts before the context fills up",
        ["运行模式"] = "Run mode",
        ["Adaptive Thinking：先思考再行动，按置信度动态分配思考深度"] = "Adaptive Thinking: think before acting; allocate thinking depth by confidence",
        ["Instant：不思考，直接输出最短动作，延迟最低"] = "Instant: no thinking; output the shortest action with minimal latency",
        ["快捷键"] = "Shortcuts",
        ["打开模型选择"] = "Open model picker",
        ["开始 / 继续（输入框内为发送）"] = "Start / Resume (send inside the composer)",
        ["暂停并释放按键"] = "Pause and release keys",
        ["刷新模型列表（Ctrl+L）"] = "Refresh model list (Ctrl+L)",
        ["加载所选模型到显存（Ollama）或校验远端接口（OpenAI 兼容）"] = "Load the selected model into VRAM (Ollama) or verify the remote endpoint (OpenAI-compatible)",
        ["卸载模型"] = "Unload Model",
        ["卸载模型并释放显存（运行中会先安全停止会话）"] = "Unload the model and free VRAM (stops a running session safely first)",
        ["模型服务设置（Ollama / OpenAI 兼容）"] = "Settings (model service & interface language)",
        ["模型服务设置"] = "Settings",
        ["Ollama 支持真正加载/卸载模型并管理显存；OpenAI 兼容接口适用于 vLLM、LM Studio、llama.cpp server 或云端 API。"] = "Ollama supports real model load/unload and VRAM management; OpenAI-compatible endpoints work with vLLM, LM Studio, llama.cpp server or cloud APIs.",
        ["服务地址"] = "Service URL",
        ["例如 http://127.0.0.1:11434；可只填根地址，程序会自动补全 /v1。"] = "e.g. http://127.0.0.1:11434; a bare root URL gets /v1 appended automatically.",
        ["API Key（可选）"] = "API Key (optional)",
        ["本地服务通常留空；仅保存在本机 settings.json"] = "Usually empty for local services; stored only in settings.json on this PC",
        ["附加请求参数（可选 JSON）"] = "Extra request body (optional JSON)",
        ["例：{\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}"] = "e.g. {\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}",
        ["会合并进对话请求体。占位符 __THINK__ 在动态思考时为 true、瞬时动作为 false；很适合 vLLM 上的 Qwen3-VL 等模型。"] = "Merged into the chat request body. The __THINK__ placeholder is true in Adaptive Thinking and false in Instant Action; handy for Qwen3-VL and similar models on vLLM.",
        ["取消"] = "Cancel",
        ["保存并刷新模型"] = "Save & Refresh Models",
        ["最新画面"] = "Latest frame",
        ["思考与操作"] = "Thinking & Actions",
        ["清空记忆"] = "Clear Memory",
        ["清空最近 24 秒画面、历史思考与日志（运行中不可用）"] = "Clear the last 24 s of frames, thought history and log (disabled while running)",
        ["模型思考与操作日志会出现在这里"] = "Model thinking and actions will appear here",
        ["加载模型并开始后，每轮规划、置信度、思考预算与动作都会实时显示"] = "After loading a model and starting, each turn's plan, confidence, thinking budget and actions are shown live",
        ["↓ 回到底部"] = "↓ Jump to latest",
        ["发送信息给模型（补充目标或纠偏；Enter 发送，可附图片）"] = "Message the model (refine goals or correct it; Enter sends; images allowed)",
        ["运行中点击这里会自动暂停；发送后会自动恢复并把指令交给模型。支持点击图片按钮选择文件，或直接 Ctrl+V 粘贴截图"] = "Focusing this box pauses the run; sending resumes it and hands the note to the model. Use the image button or Ctrl+V to attach screenshots",
        ["上下文占用"] = "Context usage",
        ["开始 / 继续（Ctrl+Enter）"] = "Start / Resume (Ctrl+Enter)",
        ["暂停"] = "Pause",
        ["暂停并释放全部按键（Ctrl+Shift+P）"] = "Pause and release all keys (Ctrl+Shift+P)",
        ["添加图片发给模型（也可直接 Ctrl+V 粘贴截图，最多 4 张）"] = "Attach images for the model (or Ctrl+V a screenshot; up to 4)",
        ["发送给模型（Enter）"] = "Send to the model (Enter)",
        ["提示词"] = "Prompt",
        ["任务目标"] = "Task goal",
        ["自动保存"] = "Auto-saved",
        ["告诉模型玩什么、目标是什么、有哪些限制。它会在每一轮思考中优先遵守。"] = "Tell the model what to play, the goal and any constraints. It is prioritized in every planning turn.",
        ["输入给模型的游戏提示词…"] = "Game prompt for the model…",
        ["动作协议自动注入"] = "Action protocol auto-injected",
        ["追加场景策略"] = "Append scenario strategy",
        ["探索解谜"] = "Explore & Puzzle",
        ["把探索解谜策略追加到当前提示词"] = "Append the exploration & puzzle strategy to the prompt",
        ["动作战斗"] = "Combat",
        ["把动作战斗策略追加到当前提示词"] = "Append the action combat strategy to the prompt",
        ["竞速驾驶"] = "Racing & Driving",
        ["把竞速驾驶策略追加到当前提示词"] = "Append the racing & driving strategy to the prompt",
        ["点击会把对应策略追加到提示词末尾，不会覆盖你已写的内容。"] = "Appends the strategy to the end of the prompt without overwriting your text.",
        ["界面语言"] = "Interface language",
        ["模型服务"] = "Model service",
        ["切换界面语言（中文 / English）"] = "Switch interface language (中文 / English)",
        ["上下文长度"] = "Context length",
        ["画面会以 1280×720 · 5 Hz 送入模型"] = "Frames are sent at 1280×720 · 5 Hz",
        ["0 字"] = "0 chars",
        ["服务地址必须是 http:// 或 https:// 开头的完整 URL。"] = "The service URL must be a full URL starting with http:// or https://.",
        ["附加请求参数必须是一个 JSON 对象，例如 {\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}。"] = "Extra request body must be a JSON object, e.g. {\"chat_template_kwargs\":{\"enable_thinking\":\"__THINK__\"}}.",
        ["附加请求参数不是合法 JSON："] = "Extra request body is not valid JSON: ",
    };

    /// <summary>当前界面语言（zh-CN 或 en-US）。</summary>
    public static string Language { get; private set; } = Chinese;

    public static bool IsEnglish => string.Equals(Language, English, StringComparison.Ordinal);

    /// <summary>界面语言真正变化后触发（界面刷新由订阅者完成）。</summary>
    public static event Action? LanguageChanged;

    /// <summary>把中文原文翻译成当前界面语言；当前为中文或缺少译文时原样返回中文。</summary>
    public static string T(string chinese)
    {
        if (!IsEnglish) return chinese;
        return EnglishTable.TryGetValue(chinese, out var english) ? english : chinese;
    }

    /// <summary>带占位符的文案：先把模板翻译成当前语言，再按 InvariantCulture 做 string.Format。</summary>
    public static string F(string chineseFormat, params object?[] args)
        => string.Format(CultureInfo.InvariantCulture, T(chineseFormat), args);

    /// <summary>把用户设置中的语言字符串规整为 zh-CN 或 en-US（空值/未知值回退中文）。</summary>
    public static string Normalize(string? language)
        => string.Equals(language, English, StringComparison.OrdinalIgnoreCase) ? English : Chinese;

    /// <summary>切换界面语言并同步线程的 UI 文化（框架与 .NET 内置资源会随语言变化）。</summary>
    public static void SetLanguage(string? language, bool notify = true)
    {
        var normalized = Normalize(language);
        var changed = normalized != Language;
        Language = normalized;

        try
        {
            var culture = CultureInfo.GetCultureInfo(normalized);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
            Thread.CurrentThread.CurrentUICulture = culture;
            Thread.CurrentThread.CurrentCulture = culture;
        }
        catch
        {
            // 文化同步失败不影响界面文案切换。
        }

        if (changed && notify) LanguageChanged?.Invoke();
    }
}
