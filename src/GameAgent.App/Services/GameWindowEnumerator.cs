using System.Diagnostics;
using System.Text;
using GameAgent.Core.Models;

namespace GameAgent.App.Services;

/// <summary>
/// 枚举当前桌面上“像游戏窗口”的顶层窗口：可见、未最小化、未被 DWM 隐藏、有标题、客户区至少 320×180。
/// 排除 GameAgent 自身、任务栏/桌面/开始菜单/UWP 应用外壳窗口。仅作为选择器候选，不保证每个窗口都能被捕获。
/// </summary>
public static class GameWindowEnumerator
{
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "ApplicationFrameWindow", "Windows.UI.Core.CoreWindow",
        "MultitaskingViewFrame", "ForegroundStaging", "Xaml_WindowedPopupClass",
        "TaskListThumbnailWnd", "SysShadow", "IME", "MSCTFIME UI"
    };

    public static IReadOnlyList<GameProcessInfo> Enumerate()
    {
        var ownPid = (uint)Environment.ProcessId;
        var results = new List<GameProcessInfo>();

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            try
            {
                if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd)) return true;

                var titleLength = NativeMethods.GetWindowTextLengthW(hWnd);
                if (titleLength <= 0) return true;
                var titleBuilder = new StringBuilder(titleLength + 2);
                NativeMethods.GetWindowTextW(hWnd, titleBuilder, titleBuilder.Capacity);
                var title = titleBuilder.ToString().Trim();
                if (title.Length == 0) return true;

                var classBuilder = new StringBuilder(256);
                NativeMethods.GetClassNameW(hWnd, classBuilder, classBuilder.Capacity);
                var className = classBuilder.ToString();
                if (ExcludedClasses.Contains(className)) return true;

                // DWM 隐藏的窗口（例如挂在后台的 UWP 应用）不算可见窗口。
                if (NativeMethods.DwmGetWindowAttribute(hWnd, NativeMethods.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                NativeMethods.GetWindowThreadProcessId(hWnd, out var pid);
                if (pid == 0 || pid == ownPid) return true;

                if (!NativeMethods.GetClientRect(hWnd, out var rect) || rect.Width < 320 || rect.Height < 180) return true;

                string processName;
                try
                {
                    using var process = Process.GetProcessById((int)pid);
                    processName = process.ProcessName;
                }
                catch
                {
                    return true;
                }
                if (string.IsNullOrWhiteSpace(processName)) return true;

                results.Add(new GameProcessInfo((int)pid, processName, title, hWnd, rect.Width, rect.Height));
            }
            catch
            {
                // 枚举过程中窗口可能被销毁，跳过即可。
            }
            return true;
        }, nint.Zero);

        return results
            .GroupBy(p => p.Handle)
            .Select(g => g.First())
            .OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Pid)
            .ToList();
    }

    /// <summary>读取窗口当前客户区尺寸；窗口无效或最小化时返回 false。</summary>
    public static bool TryGetClientSize(nint hWnd, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (hWnd == nint.Zero || !NativeMethods.IsWindow(hWnd) || NativeMethods.IsIconic(hWnd)) return false;
        if (!NativeMethods.GetClientRect(hWnd, out var rect)) return false;
        width = rect.Width;
        height = rect.Height;
        return width > 0 && height > 0;
    }
}
