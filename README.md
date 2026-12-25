# GameAgent

像人一样**看屏幕、用键鼠、边玩边想**的通用游戏智能体桌面程序（WinUI 3 / 液态玻璃界面）。

> **项目的由来**:看到 [Lumine 2](https://github.com/LumineResearch/Lumine2) 之后很想自己试试,但手头的电脑配置不够,于是写了这个。

GameAgent 不读取游戏内存、不注入进程、不依赖游戏 API，也不需要为某款游戏单独写脚本。它把一个真实游戏窗口当作"眼睛"和"手"：

- **眼睛**：以 5 Hz 读取游戏窗口画面，缩放到 1280×720 的 JPEG 送给视觉语言模型；
- **手**：以 30 Hz 的节拍通过系统级 `SendInput` 输出键盘扫描码与鼠标相对位移，支持移动插值、按键长按与自动释放；
- **记忆**：把最近 24 秒的画面压缩成一张 2×3 的"记忆拼图"，把最近 15 分钟的思考与动作摘要写进日志，下一轮提示词只带当前帧 + 拼图 + 关键记忆；
- **思考**：`Adaptive Thinking` 模式下按置信度动态分配思考预算（深度 896 → 标准 384 → 轻量 160 → 极简 96 tokens），`Instant` 模式下完全不思考，只输出最短动作。

> 仓库里还附带一份**可以直接在浏览器打开的高保真交互原型** [`design/preview.html`](design/preview.html)，它在视觉、布局与交互上按 WinUI 3 实现 1:1 复刻了下面的界面，便于在没有 Windows 环境时预览与评审。

---

## 界面一览

三栏布局，纯白画布 + 白色到冷灰的玻璃卡片（26px 圆角、发丝边框、顶部高光），主按钮为深色石墨胶囊：

| 区域 | 内容 |
| --- | --- |
| 左栏（控制） | 选择控制的游戏进程、模型观察频率（Hz）、键鼠操作频率（Hz）、模型上下文长度滑块（8K–256K，默认 168K）、运行模式分段开关（动态思考 / 瞬时动作）、快捷键提示 |
| 中栏（工作区） | 顶部"选择要加载的模型 Ctrl+L"胶囊 + 加载模型 / 卸载模型 / 服务设置 / 语言切换（中 / EN）按钮；游戏画面预览窗（实时 / 暂停遮罩 / 状态胶囊）；"思考与操作"日志卡片；底部输入框（上下文占用圆环、开始、暂停、发送） |
| 右栏（提示词） | 给模型的游戏提示词大输入框（自动保存到本机）、字数统计、追加场景策略按钮（探索解谜 / 动作战斗 / 竞速驾驶） |

### 界面预览

| 运行中（动态思考） | 模型选择浮层 | 已暂停 |
| --- | --- | --- |
| ![主界面](design/screenshot-main.png) | ![模型选择](design/screenshot-model-flyout.png) | ![暂停](design/screenshot-paused.png) |

以上截图来自 [`design/preview.html`](design/preview.html)（Chromium 1480×940，与 WinUI 3 XAML 同一套尺寸、间距与配色）。在浏览器里打开它可以直接体验：切换模式、拖动上下文滑块、打开进程 / 模型 / 设置浮层、加载与卸载模型、开始与暂停、发送补充指令、追加场景策略、清空记忆，以及 `Ctrl+L` / `Ctrl+Enter` / `Ctrl+Shift+P` 快捷键。初始状态是一个"模型已加载、正在游玩《遗落灯塔》"的运行中演示会话，数据均为演示用的本地模拟。

界面上的所有功能点：

1. **加载模型 / 卸载模型**：Ollama 走原生 `/api/generate` + `keep_alive="30m"` 真正载入显存并读 `/api/ps` 显示 VRAM；卸载用 `keep_alive=0` 立即释放。OpenAI 兼容服务（vLLM / LM Studio / llama.cpp server / 云端 API）的"加载"会发一次最小对话校验连通性与模型名，"卸载"只解除本程序绑定。
2. **游戏进程下拉**：只列出可见、未最小化、有标题的桌面窗口，显示进程名、窗口标题、客户区尺寸与 PID，支持手动刷新（`Ctrl+L` 用于模型，进程列表在浮层右上角刷新）。
3. **频率输入框**：观察频率 0.5–10 Hz（默认 5），键鼠频率 5–60 Hz（默认 30），失焦或回车校验并钳制，提示文字实时换算为"每 N 毫秒一帧 / 一拍"。
4. **游戏提示词**：每一轮规划都作为【游戏任务】放进用户消息，模型被要求在思考中优先遵守；自动保存，空内容会回落到默认提示词。
5. **开始 / 暂停**：开始前会激活目标窗口并把焦点交给它；运行中焦点一旦离开游戏窗口会自动暂停并释放全部按键；暂停立即释放所有已按下的键与鼠标键。
6. **思考过程与操作记录 + 画面预览**：每一轮显示思考文本（按档位着色）、动作摘要、置信度、思考预算、延迟、token 用量、解析失败原因；预览窗显示智能体实际看到的 1280×720 画面。
7. **Adaptive Thinking / Instant**：所有模式相关的差异（思考预算、提示词、记忆拼图、动作上限、计划时长上限、lookahead）都由模式推导。

---

## 环境要求

- Windows 10 1809（17763）及以上 / Windows 11，x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Visual Studio 2022（17.8+，可选，用于开发调试）
- 无需安装 Windows App Runtime：工程是未打包（`WindowsPackageType=None`）+ 自包含 Windows App SDK（`WindowsAppSDKSelfContained=true`），运行库随发布目录一起拷贝

### 模型服务（二选一）

**A. Ollama（本地，推荐个人使用）**

```powershell
ollama pull qwen2.5vl:7b        # 或 llama3.2-vision、gemma3 等视觉模型
```

应用默认连接 `http://127.0.0.1:11434`。

**B. OpenAI 兼容服务（vLLM / LM Studio / llama.cpp server / 云端）**

vLLM 示例（Qwen2.5-VL / Qwen3-VL）：

```powershell
vllm serve Qwen/Qwen2.5-VL-7B-Instruct --port 8000 --limit-mm-per-prompt image=2 --max-model-len 32768
```

在应用右上角 ⚙ 设置中把服务地址改为 `http://127.0.0.1:8000`（程序会自动补全 `/v1`），按需填 API Key 与"附加请求参数"：

```json
{ "chat_template_kwargs": { "enable_thinking": "__THINK__" } }
```

请求体里的 `__THINK__`（动态思考为 `true`、瞬时动作为 `false`）与 `__BUDGET__`（本轮的思考 token 预算）会在发送前被替换。

> 上下文长度滑块（8K–256K）同时影响两件事：服务端应使用不小于该值的 `max_model_len`；程序内部按它计算提示词预算，超限时按优先级舍弃旧思考与记忆拼图。模型服务的真实窗口以服务端返回的上下文上限为准（如 Ollama 不返回时回落到滑块值）。

---

## 构建与运行（Windows）

```powershell
git clone https://github.com/tangji2684/GameAgent.git GameAgent
cd GameAgent
.\build.ps1                 # 跑测试 + 发布自包含版本到 dist\GameAgent-win-x64
.\dist\GameAgent-win-x64\GameAgent.exe
```

`build.ps1` 做的事：

1. `dotnet test tests/GameAgent.Core.Tests`（83 个单元测试，覆盖记忆、提示词、预算策略、解析器、执行器、模型客户端）；
2. `dotnet publish src/GameAgent.App -c Release -r win-x64 --self-contained true -p:WindowsPackageType=None`；
3. 用 `tools\TidyPublish` 整理发布目录（见下方「发布目录结构」）；
4. 输出目录 `dist\GameAgent-win-x64\`，双击 `GameAgent.exe` 即可。

也可以用 Visual Studio 2022 直接打开 `GameAgent.sln`，把 `GameAgent.App` 设为启动项目，平台选 `x64`。

### 发布目录结构

直接 `dotnet publish` 得到的目录有 300 多个文件与 80 多个语言文件夹，`build.ps1` 会调用 `tools\TidyPublish` 整理成：

| 位置 | 内容 |
| --- | --- |
| 根目录（约 80 个文件） | `GameAgent.exe`、`GameAgent.dll`、`GameAgent.pri`、`GameAgent.deps.json` / `runtimeconfig.json`、`Assets/`、`zh-CN/`、`en-us/`，以及 Windows App SDK 与 .NET 的原生运行库（`coreclr.dll`、`Microsoft.ui.xaml.dll`、`onnxruntime.dll` 等 60 多个 DLL）和 `GameAgent.dll` / `System.Private.CoreLib.dll` / `System.Runtime.dll` 三个托管程序集 |
| `lib\` | 其余的 200 多个托管程序集（.NET 运行时库、WinUI 与 Windows SDK 投影、`GameAgent.Core.dll` 等）。应用在 `Program.Main` 与模块初始化器里注册了 `AssemblyResolve`（`Services\LibraryResolver.cs`），按需从 `lib\` 加载 |
| `metadata\` | 编译期使用的 WinRT 元数据（`*.winmd`） |
| `symbols\` | 调试符号（`*.pdb`） |
| `tools\` | `createdump.exe` |

> 为什么不能把所有 DLL 都放进子目录：Windows 加载器只从 **exe 所在目录**解析原生 DLL 及其相互依赖（`Microsoft.ui.xaml.dll` 会按名字加载 `CoreMessagingXP.dll`、`DWriteCore.dll` 等），把原生 DLL 移走会导致程序无法启动，所以它们必须留在根目录。
>
> 那 80 多个 `zh-CN`、`sk-SK`、`vi-VN` 之类的文件夹是 **WinUI 框架自带的多语言资源**（里面只有 `Microsoft.ui.xaml.dll.mui` 与 `Microsoft.UI.Xaml.Phone.dll.mui`，用于文本框右键菜单等 WinUI 内置文字的本地化），与 GameAgent 自己的界面语言无关。整理时只保留 `zh-CN` 与 `en-us`，其余删除（缺少时 WinUI 会回退到默认资源，不影响功能）。GameAgent 自己的界面语言在程序内切换（见下）。

> 若目标游戏以管理员身份运行（不少 3A 游戏的反作弊服务会这样），请同样**以管理员身份启动 GameAgent**，否则 Windows 的 UIPI 会静默丢弃发往高完整性进程的键鼠输入。

---

## 使用步骤

1. 启动游戏，进入可操作状态（窗口或独占全屏/无边框窗口均可，程序读取的是目标窗口在屏幕上的客户区像素）。
2. 打开 GameAgent，右上角 ⚙ 确认模型服务地址，点模型胶囊（`Ctrl+L`）选模型 → **加载模型**。
3. 左栏选择要控制的游戏进程。
4. 在右栏写清目标与限制（例如"目标是推进到第一章的灯塔；看到可交互物体先靠近再按 E；不要进菜单乱点"）。
5. 选运行模式，点 **开始**（`Ctrl+Enter`）。程序会把游戏窗口激活到前台后开始采集与规划。
6. 运行过程中：
   - 在底部输入框补充指令或纠偏（进入输入框会自动暂停），回车发送后会自动恢复运行并把指令作为【用户补充指令】交给模型；
   - 输入框右侧的图片按钮可以添加 1–4 张图片（PNG/JPG/BMP），也可以直接在输入框里 `Ctrl+V` 粘贴截图；图片会随这条补充指令一起发给模型（排在当前画面与记忆拼图之后，并在提示词里标明图号）；
   - `Ctrl+Shift+P` 或 **暂停** 立即松开全部按键并冻结逻辑时间；
   - 鼠标/键盘切出游戏窗口会在 33 毫秒内被检测到并自动暂停。
7. 界面语言：点击模型栏最右侧的 **中 / EN** 按钮可一键切换简体中文 / English；也可以点 ⚙ 设置，在「界面语言」里选择「简体中文」或「English」。切换立即生效并保存到 `settings.json` 的 `uiLanguage` 字段（下次启动保持）。界面语言只影响程序界面，发给模型的提示词与动作协议仍为中文（对中文视觉模型更稳定）。

### 快捷键

| 快捷键 | 作用 |
| --- | --- |
| `Ctrl + L` | 打开模型选择浮层 |
| `Ctrl + Enter` | 开始 / 继续；焦点在底部输入框时改为发送指令 |
| `Ctrl + Shift + P` | 暂停并释放全部按键 |

---

## 工作模式

| | Adaptive Thinking（动态思考） | Instant（瞬时动作） |
| --- | --- | --- |
| 思考内容 | 先输出 `think`，再给动作 | 不思考（预算 0，`AllowReasoning=false`，`max_tokens=384`） |
| 画面输入 | 当前帧 + 最近 24 秒的 6 格记忆拼图 | 仅当前帧 |
| 提示词历史 | 最近 2 条 + 数分钟前抽样 3 条 + 5 分钟内记忆锚点 | 无 |
| 单计划上限 | 24 步 / 2400 ms / 位移 1600 px | 8 步 / 520 ms / 位移 1200 px |
| 适用场景 | 探索、解谜、需要长期目标与纠错 | Boss 战、竞速、格挡闪避等反应型操作 |

动态思考的预算策略（`ThinkingBudgetPolicy`）：

| 档位 | 思考预算 | 触发条件（Adaptive） |
| --- | --- | --- |
| 深度 High | 896 tokens | 首轮、模式切换、上一轮解析失败、置信度 < 0.60、每 25 秒周期复核 |
| 标准 Medium | 384 tokens | 常规轮次 |
| 轻量 Low | 160 tokens | 连续 3 轮高置信度（≥ 0.72） |
| 极简 Minimal | 96 tokens | 连续 6 轮高置信度 |
| Off | 0 tokens | Instant 模式 |

输出预留 640 tokens 专门给 JSON 计划本身（与思考预算分开计算，防止推理模型把预算耗在 reasoning_content 上、导致 `actions` 被截断）；解析失败重试时每次再追加 256 tokens（上限 768）。如果输出仍被 `finish_reason=length` 截断在 `actions` 数组中途，解析器会保留其中已经完整闭合的动作对象继续执行。规划线程用 EWMA 预测上一轮延迟，Adaptive 的 lookahead 为 `clamp(1.1×延迟, 120, 900) ms`，Instant 为 `clamp(1.05×延迟, 100, 420) ms`，用来决定"当前计划还剩多久时提前发起下一次规划"，保证动作尽量无缝衔接。

---

## 动作协议

模型每轮只输出一个 JSON（允许包在代码块或解释文字里，解析器会提取第一个平衡的 `{...}`）：

```json
{
  "think": "角色在悬崖边，前方有宝箱。先按住 W 靠近，再按 E 交互。",
  "memory": "已到达悬崖边宝箱处，正在尝试开启",
  "confidence": 0.82,
  "actions": [
    { "op": "key_down", "key": "W" },
    { "op": "move", "dx": 240, "dy": -30, "duration_ms": 160 },
    { "op": "tap", "key": "E", "hold_ms": 60 },
    { "op": "key_up", "key": "W" }
  ]
}
```

| 字段 | 说明 |
| --- | --- |
| `op` | `key_down` / `key_up` / `tap` / `move` / `click` / `scroll` / `wait` / `release_all` |
| `key` | 字母 A–Z、0–9、Space、Enter、Esc、Tab、Backspace、Shift、Ctrl、Alt、方向键、Insert/Delete/Home/End/PageUp/PageDown、CapsLock、F1–F12（不区分大小写，支持常见别名） |
| 鼠标 | `move` 用相对位移 `dx`/`dy`（像素，正右正下）；`click` 用 `button` = left/right/middle；`scroll` 用 `wheel_delta`（正数向上） |
| 数值钳制 | 每步持续时间、位移、等待时间都会按模式上限钳制；总时长、总步数超限会直接判为无效计划并带上限提示重试 |
| 安全 | 计划结束、被新计划替换、会话暂停/停止时，执行器自动对仍处于按下状态的键与鼠标键发送释放事件（`release_all` 等价） |

`Instant` 模式要求模型把 `think` 输出为空字符串 `""`、只给最短动作，单计划最多 8 步、520 ms；即使模型仍在 `reasoning_content` 里输出了分析，解析器也只会取用 JSON 里的动作。

---

## 项目结构

```
GameAgent/
├─ GameAgent.sln
├─ build.ps1                      # 测试 + 发布脚本
├─ LICENSE                        # MIT 许可证
├─ .github/workflows/             # CI：在 Linux runner 上运行 Core 单元测试
├─ design/preview.html            # 高保真交互原型（浏览器直接打开）
├─ docs/architecture.md           # 架构、线程模型、内存与上下文预算细节
├─ src/
│  ├─ GameAgent.Core/             # 平台无关库（net8.0，可在 Linux/macOS 上编译与测试）
│  │  ├─ Models/                  # 设置、动作协议、按键表、上下文用量、对话模型
│  │  ├─ Memory/                  # 24 秒帧环形缓冲 + 2×3 拼图；15 分钟思考日志
│  │  ├─ Planning/                # Token 估算、提示词构建、思考预算策略、计划解析
│  │  ├─ Execution/               # 计划执行器（移动插值、自动释放）、暂停闸门、逻辑时钟
│  │  ├─ Providers/               # Ollama / OpenAI 兼容客户端，中文错误包装
│  │  └─ Settings/                # settings.json 读写
│  └─ GameAgent.App/              # WinUI 3 桌面应用（net8.0-windows）
│     ├─ Program.cs               # 自定义入口 Main：先注册 lib\ 程序集解析再启动 WinUI
│     ├─ MainWindow.xaml(.cs)     # 三栏液态玻璃界面与全部交互（含界面语言切换 ApplyLanguage）
│     ├─ Controls/LiquidSlider    # 自绘滑块（拖动 / 方向键 / Home / End / PageUp/Down）
│     ├─ Styles/Theme.xaml        # 颜色、玻璃画刷、胶囊/分段按钮模板、浮层样式
│     ├─ Services/                # 画面捕获、键鼠注入、窗口枚举、AgentRuntime、拼图合成、
│     │                           # Localization（中英文案表）、LibraryResolver（从 lib\ 加载程序集）
│     └─ Assets/app.ico
├─ tools/TidyPublish/             # 发布目录整理工具（托管库 → lib\、精简语言目录与元数据）
└─ tests/GameAgent.Core.Tests/    # xunit：83 个测试
```

`GameAgent.Core` 不引用任何 Windows API，因此算法与协议部分可以跨平台单元测试；`GameAgent.App` 才是 Windows 专属的"眼睛、手和界面"。

---

## 用户数据与重置

GameAgent 只在本机保存**一个**用户文件，它不在程序发布目录（exe 旁），也不会同步到别处：

```
%LOCALAPPDATA%\GameAgent\settings.json
```

即 `C:\Users\<用户名>\AppData\Local\GameAgent\settings.json`；在资源管理器地址栏输入 `%LOCALAPPDATA%\GameAgent` 回车即可打开。

保存的内容：模型 Provider、服务地址、**API Key（明文）**、附加请求参数、上次选择的模型、游戏提示词、上下文长度、观察 / 键鼠频率、运行模式、温度、界面语言（`uiLanguage`）与上次选择的游戏进程（`lastProcessKey`）。

- 画面帧、24 秒记忆拼图、思考日志与模型对话都只保存在内存里，程序退出即清空；程序不会向自身发布目录写入任何文件。
- 保存设置时会先写 `settings.json.tmp`，再原子替换为 `settings.json`，正常不会残留。
- **重置为默认设置**：先关闭 GameAgent，删除 `settings.json` 或整个 `%LOCALAPPDATA%\GameAgent` 文件夹，下次启动会自动重新生成。
- **迁移设置**：把 `settings.json` 复制到另一台电脑的相同位置即可。由于其中的 API Key 是明文，请勿把它提交到 Git 仓库或随发布包分享（本仓库的 `.gitignore` 已忽略 `settings.json`）。

---

## 安全与边界

- **焦点守卫**：执行线程在每个动作发出前（30 Hz 节拍）都会检查前台窗口是否属于目标进程（`GetAncestor(GA_ROOT)` 比较）；一旦焦点离开，立刻释放按键、自动暂停，并在日志与 Toast 里说明原因。
- **永不卡键**：任何退出路径（正常停止、暂停、窗口关闭、未处理异常）都会调用 `InputInjector.EmergencyReleaseAll()`；输入注入器自己记录所有键盘 VK 与鼠标键的按下状态，只释放自己按下的键。
- **不做的事**：不读写游戏进程内存、不注入 DLL、不挂钩驱动、不修改游戏文件、不模拟手柄。它只做两件和人一样的事：截图、发键鼠事件。
- **请只在允许自动化输入的场景使用**：多数竞技类在线游戏的服务条款禁止自动输入，在这些游戏里使用可能导致封号；请自行确认目标游戏的政策，优先用于单机 3A、模拟器、格斗/动作游戏的辅助或离线研究。
- **隐私**：画面与提示词只发送给你在设置里填写的模型服务地址；设置保存在 `%LOCALAPPDATA%\GameAgent\settings.json`，其中 API Key 为明文本机存储（详见上方「用户数据与重置」）。

## 已知限制

- 模型服务必须支持**视觉输入**（多模态）；纯文本模型无法工作。
- 没有视觉模型时无法准确感知画面元素，**小模型（<7B）在复杂 3A 游戏里的操作质量有限**；建议至少 7B 级别的视觉指令模型，且上下文开到 16K 以上。
- Windows 的 `SendInput` 对独占全屏 DirectX 游戏通常有效，但个别使用 Raw Input 且屏蔽合成的游戏可能不响应；这类游戏请改用无边框窗口模式。
- 界面交互（WinUI 3 真实渲染、浮层点击外部收起、系统文件选择器、浮层内语言切换等）依赖真实 Windows 桌面环境；构建、单元测试、XAML 编译与自包含发布均已通过验证。

## 测试

```bash
dotnet test tests/GameAgent.Core.Tests/GameAgent.Core.Tests.csproj
# Passed! - Failed: 0, Passed: 83, Skipped: 0, Total: 83
```

更详细的线程模型、记忆与上下文预算、模型客户端行为，见 [`docs/architecture.md`](docs/architecture.md)。

---

## 参与开发

- **环境**：.NET 8 SDK。`GameAgent.Core` 与测试项目是平台无关的 `net8.0`，可在 Linux / macOS 上直接编译与测试；`GameAgent.App` 是 WinUI 3 桌面应用，需要 Windows 10/11 x64（NuGet 会自动还原 Windows App SDK）。
- **改 Core 先跑测试**：`dotnet test tests/GameAgent.Core.Tests/GameAgent.Core.Tests.csproj`。新增解析、预算、执行器或客户端行为时，请同步补 xunit 测试。
- **本地化**：界面文案同时维护中文与英文两套；新增或修改界面文字时请同步更新 `src/GameAgent.App/Services/Localization.cs` 的英文对照表，保证 **中 / EN** 切换后完整可用。
- **提交前**：在 Windows 上执行一次 `.\build.ps1`，确认测试与自包含发布都能通过。
- **反馈与贡献**：欢迎通过 Issue 反馈兼容性问题、模型表现与功能建议，也欢迎直接提交 Pull Request。提交前请说明所验证的游戏 / 模型 / 系统环境。

---

## 许可证

本项目以 [MIT License](LICENSE) 开源，可自由使用、修改、分发与商用，请保留版权与许可声明。

