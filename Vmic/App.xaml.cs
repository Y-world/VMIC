using System.Windows;

namespace Vmic;

public partial class App : Application
{
    private Mutex? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            instance = new Mutex(true, @"Global\VMIC.Desktop.v1", out bool first);
            if (!first)
            {
                MessageBox.Show("VMIC 已在运行。", "VMIC");
                Shutdown();
                return;
            }
        }
        catch (UnauthorizedAccessException)
        {
            MessageBox.Show("另一 Windows 会话正在使用 VMIC。", "VMIC");
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
