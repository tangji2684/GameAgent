using GameAgent.App.Services;
using Microsoft.UI.Xaml;

namespace GameAgent.App;

public partial class App : Application
{
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // 进程即将退出时尽最大努力释放所有由本进程按下的键与鼠标键，避免卡键。
        try
        {
            InputInjector.EmergencyReleaseAll();
        }
        catch
        {
            // ignored
        }
    }
}
