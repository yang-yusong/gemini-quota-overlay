using System.Windows;

namespace OverlayProbe;

public partial class App : System.Windows.Application
{
    private OverlayWindow? _overlayWindow;
    private TrayHost? _trayHost;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var config = OverlayConfig.Load();

        _trayHost = new TrayHost(
            onResetPosition: () => Dispatcher.Invoke(() => _overlayWindow?.ResetToDefaultPosition()),
            onExit: () => Dispatcher.Invoke(ExitApplication));

        _overlayWindow = new OverlayWindow(
            config: config,
            onAttachmentChanged: attached => Dispatcher.Invoke(() => _trayHost?.UpdateAttachmentStatus(attached)),
            onExitRequested: ExitApplication);

        MainWindow = _overlayWindow;
        _overlayWindow.Show();
    }

    private void ExitApplication()
    {
        _overlayWindow?.Close();
        _trayHost?.Dispose();
        _trayHost = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayHost?.Dispose();
        _trayHost = null;
        base.OnExit(e);
    }
}
