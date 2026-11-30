using Velopack;

namespace ImageArchiver.Wpf;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        // Must be the first thing to run: handles Velopack's install/update/uninstall hooks
        // and may exit the process. Don't swallow exceptions here.
        VelopackApp.Build().Run();

        // Check GitHub for a newer version in the background; it installs after the app closes.
        BackgroundUpdate.Start(AboutWindow.RepoUrl);

        var app = new App();
        app.InitializeComponent();
        app.Run();

        BackgroundUpdate.ApplyOnExit();
    }
}
