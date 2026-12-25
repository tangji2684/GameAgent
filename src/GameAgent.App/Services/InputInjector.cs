using System.Runtime.InteropServices;
using GameAgent.Core.Models;

namespace GameAgent.App.Services;

public sealed class InputInjectionException : Exception
{
    public InputInjectionException(string message) : base(message) { }
}

/// <summary>
/// 系统级键鼠注入：把平台无关的 InputEvent 翻译成 Win32 SendInput。
/// 键盘使用扫描码（兼容 DirectInput / Raw Input 游戏），鼠标移动使用相对位移。
/// 全局跟踪当前仍按下的键与鼠标键，进程异常退出时由 EmergencyReleaseAll() 尽力释放，避免卡键。
/// </summary>
public sealed class InputInjector : IDisposable
{
    private static readonly object GlobalGate = new();
    private static readonly HashSet<int> GlobalHeldKeys = new();    // vk | (extended << 16)
    private static readonly HashSet<int> GlobalHeldButtons = new(); // 0 left, 1 right, 2 middle
    private static readonly int InputSize = Marshal.SizeOf<NativeMethods.INPUT>();
    private bool _disposed;

    /// <summary>向当前前台窗口发送一批输入事件。任一事件未被系统接受时抛出 InputInjectionException。</summary>
    public void Inject(IReadOnlyList<InputEvent> events)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(InputInjector));
        if (events == null || events.Count == 0) return;

        TrackGlobal(events, add: true);

        var inputs = new NativeMethods.INPUT[events.Count];
        for (var i = 0; i < events.Count; i++) inputs[i] = BuildInput(events[i]);

        var sent = NativeMethods.SendInput((uint)inputs.Length, inputs, InputSize);
        if (sent != inputs.Length)
        {
            var error = Marshal.GetLastWin32Error();
            TrackGlobal(events, add: false);
            throw new InputInjectionException(
                Localization.F("SendInput 仅被系统接受 {0}/{1} 个事件（Win32 错误 {2}）。", sent, inputs.Length, error) +
                Localization.T("如果游戏以管理员身份运行，请同样以管理员身份运行 GameAgent；部分带反作弊保护的在线游戏也会拦截模拟输入。"));
        }
    }

    /// <summary>忽略错误地尝试发送（用于暂停/退出路径，确保释放事件不因异常中断后续释放）。</summary>
    public void TryInject(IReadOnlyList<InputEvent> events)
    {
        if (events == null || events.Count == 0) return;
        try
        {
            Inject(events);
        }
        catch
        {
            // 暂停/清理路径不应抛出。
        }
    }

    private static NativeMethods.INPUT BuildInput(InputEvent ev)
    {
        switch (ev.Kind)
        {
            case InputEventKind.KeyDown:
                return CreateKeyInput(ev.Code, ev.X != 0, keyUp: false);
            case InputEventKind.KeyUp:
                return CreateKeyInput(ev.Code, ev.X != 0, keyUp: true);
            case InputEventKind.MouseMove:
                return CreateMouseInput(NativeMethods.MOUSEEVENTF_MOVE, ev.X, ev.Y, 0);
            case InputEventKind.MouseButtonDown:
                return CreateMouseInput(ButtonDownFlag(ev.Code), 0, 0, 0);
            case InputEventKind.MouseButtonUp:
                return CreateMouseInput(ButtonUpFlag(ev.Code), 0, 0, 0);
            case InputEventKind.MouseWheel:
                return CreateMouseInput(NativeMethods.MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)ev.Value));
            default:
                throw new InputInjectionException(Localization.F("未知输入事件类型 {0}。", ev.Kind));
        }
    }

    private static NativeMethods.INPUT CreateKeyInput(int virtualKey, bool extended, bool keyUp)
    {
        var flags = 0u;
        ushort scan = (ushort)NativeMethods.MapVirtualKeyW((uint)virtualKey, NativeMethods.MAPVK_VK_TO_VSC);
        ushort vk = 0;
        if (scan != 0)
        {
            flags |= NativeMethods.KEYEVENTF_SCANCODE;
        }
        else
        {
            vk = (ushort)virtualKey;
        }
        if (extended) flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= NativeMethods.KEYEVENTF_KEYUP;

        return new NativeMethods.INPUT
        {
            Type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                Keyboard = new NativeMethods.KEYBDINPUT
                {
                    VirtualKey = vk,
                    ScanCode = scan,
                    Flags = flags,
                    Time = 0,
                    ExtraInfo = nint.Zero
                }
            }
        };
    }

    private static NativeMethods.INPUT CreateMouseInput(uint flags, int dx, int dy, uint mouseData) => new()
    {
        Type = NativeMethods.INPUT_MOUSE,
        U = new NativeMethods.InputUnion
        {
            Mouse = new NativeMethods.MOUSEINPUT
            {
                Dx = dx,
                Dy = dy,
                MouseData = mouseData,
                Flags = flags,
                Time = 0,
                ExtraInfo = nint.Zero
            }
        }
    };

    private static uint ButtonDownFlag(int button) => button switch
    {
        1 => NativeMethods.MOUSEEVENTF_RIGHTDOWN,
        2 => NativeMethods.MOUSEEVENTF_MIDDLEDOWN,
        _ => NativeMethods.MOUSEEVENTF_LEFTDOWN
    };

    private static uint ButtonUpFlag(int button) => button switch
    {
        1 => NativeMethods.MOUSEEVENTF_RIGHTUP,
        2 => NativeMethods.MOUSEEVENTF_MIDDLEUP,
        _ => NativeMethods.MOUSEEVENTF_LEFTUP
    };

    private static void TrackGlobal(IReadOnlyList<InputEvent> events, bool add)
    {
        lock (GlobalGate)
        {
            foreach (var ev in events)
            {
                switch (ev.Kind)
                {
                    case InputEventKind.KeyDown:
                    {
                        var key = (ev.Code & 0xFFFF) | ((ev.X != 0 ? 1 : 0) << 16);
                        if (add) GlobalHeldKeys.Add(key); else GlobalHeldKeys.Remove(key);
                        break;
                    }
                    case InputEventKind.KeyUp:
                    {
                        var key = (ev.Code & 0xFFFF) | ((ev.X != 0 ? 1 : 0) << 16);
                        GlobalHeldKeys.Remove(key);
                        break;
                    }
                    case InputEventKind.MouseButtonDown:
                        if (add) GlobalHeldButtons.Add(ev.Code); else GlobalHeldButtons.Remove(ev.Code);
                        break;
                    case InputEventKind.MouseButtonUp:
                        GlobalHeldButtons.Remove(ev.Code);
                        break;
                }
            }
        }
    }

    /// <summary>强制释放本进程通过 InputInjector 按下过的所有键与鼠标键（用于异常退出、窗口关闭等最后兜底）。</summary>
    public static void EmergencyReleaseAll()
    {
        var inputs = new List<NativeMethods.INPUT>();
        lock (GlobalGate)
        {
            foreach (var key in GlobalHeldKeys)
            {
                var vk = key & 0xFFFF;
                var extended = ((key >> 16) & 1) != 0;
                inputs.Add(CreateKeyInput(vk, extended, keyUp: true));
            }
            foreach (var button in GlobalHeldButtons)
            {
                inputs.Add(CreateMouseInput(ButtonUpFlag(button), 0, 0, 0));
            }
            GlobalHeldKeys.Clear();
            GlobalHeldButtons.Clear();
        }
        if (inputs.Count == 0) return;
        try
        {
            NativeMethods.SendInput((uint)inputs.Count, inputs.ToArray(), InputSize);
        }
        catch
        {
            // 最后兜底路径，忽略任何异常。
        }
    }

    // ------------------------------------------------------------ 窗口焦点

    /// <summary>当前前台窗口是否就是目标游戏窗口（按其顶层根窗口比较，允许 owned popup）。</summary>
    public static bool IsGameWindowForeground(nint targetHwnd)
    {
        if (targetHwnd == nint.Zero || !NativeMethods.IsWindow(targetHwnd)) return false;
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == nint.Zero) return false;
        var fgRoot = NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOT);
        var targetRoot = NativeMethods.GetAncestor(targetHwnd, NativeMethods.GA_ROOT);
        if (fgRoot == nint.Zero) fgRoot = foreground;
        if (targetRoot == nint.Zero) targetRoot = targetHwnd;
        if (fgRoot == targetRoot) return true;

        // 有些游戏把实际接收输入的窗口放在同一进程的另一个顶层窗口（或全屏切换时更换了窗口句柄）；
        // 前台窗口只要属于目标游戏同一进程，输入依然会送达游戏，不能因此判定切换失败。
        NativeMethods.GetWindowThreadProcessId(fgRoot, out var fgPid);
        NativeMethods.GetWindowThreadProcessId(targetRoot, out var targetPid);
        return fgPid != 0 && fgPid == targetPid;
    }

    /// <summary>
    /// 把游戏窗口激活到前台并确认焦点真正切过去了再返回。SendInput 只会发给前台窗口；点击 GameAgent 的
    /// 「开始/继续」时本进程是前台进程，通常会立刻切换成功。部分系统/游戏的前台切换不是同步完成的
    /// （GetForegroundWindow 会延迟几十到几百毫秒才更新），因此这里在超时时间内轮询确认，而不是只查一次。
    /// 切换失败时返回 false，由调用方取消本次启动。
    /// </summary>
    public static bool TryActivateWindow(nint targetHwnd, int timeoutMs = 700)
    {
        if (targetHwnd == nint.Zero || !NativeMethods.IsWindow(targetHwnd)) return false;
        if (IsGameWindowForeground(targetHwnd)) return true;

        if (NativeMethods.IsIconic(targetHwnd))
            NativeMethods.ShowWindow(targetHwnd, NativeMethods.SW_RESTORE);

        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        var attempt = 0;
        while (true)
        {
            if (attempt == 0)
                AttachAndActivate(targetHwnd);
            else if (attempt % 2 == 1)
                NativeMethods.SetForegroundWindow(targetHwnd);
            else
                NativeMethods.SwitchToThisWindow(targetHwnd, true);

            if (WaitUntilForeground(targetHwnd, attempt == 0 ? 260 : 120)) return true;
            if (Environment.TickCount64 >= deadline) break;
            attempt++;
        }
        return IsGameWindowForeground(targetHwnd);
    }

    private static void AttachAndActivate(nint targetHwnd)
    {
        // 同时附加到当前前台线程和目标窗口线程，绕过系统的前台锁定限制，让 SetForegroundWindow 生效。
        var foreground = NativeMethods.GetForegroundWindow();
        var foregroundThread = foreground != nint.Zero ? NativeMethods.GetWindowThreadProcessId(foreground, out _) : 0;
        var targetThread = NativeMethods.GetWindowThreadProcessId(targetHwnd, out _);
        var currentThread = NativeMethods.GetCurrentThreadId();
        var attachedForeground = foregroundThread != 0 && foregroundThread != currentThread
                                 && NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
        var attachedTarget = targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread
                             && NativeMethods.AttachThreadInput(currentThread, targetThread, true);
        try
        {
            NativeMethods.BringWindowToTop(targetHwnd);
            NativeMethods.SetForegroundWindow(targetHwnd);
        }
        finally
        {
            if (attachedTarget) NativeMethods.AttachThreadInput(currentThread, targetThread, false);
            if (attachedForeground) NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    private static bool WaitUntilForeground(nint targetHwnd, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            if (IsGameWindowForeground(targetHwnd)) return true;
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(15);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmergencyReleaseAll();
    }
}
