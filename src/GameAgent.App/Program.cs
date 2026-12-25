using GameAgent.App.Services;

namespace GameAgent.App;

/// <summary>
/// 自定义入口（csproj 定义了 DISABLE_XAML_GENERATED_MAIN，禁用 XAML 自动生成的 Main）：
/// 与生成的 Main 等价，唯一区别是在触碰任何 WinRT / WinUI 组件之前先注册 <see cref="LibraryResolver"/>，
/// 使整理后的 lib\ 目录中的托管程序集能够被按需解析。这里只用 System.Private.CoreLib 类型。
/// </summary>
public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        LibraryResolver.Register();

        global::WinRT.ComWrappersSupport.InitializeComWrappers();
        global::Microsoft.UI.Xaml.Application.Start(p =>
        {
            var context = new global::Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                global::Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            global::System.Threading.SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }
}
