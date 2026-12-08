using DownloadDude.Core.Orchestration;
using Microsoft.UI.Xaml;

namespace DownloadDude.App;

public partial class App : Application
{
    public static DownloadManagerService DownloadManager { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DownloadDude");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "downloaddude.db");

        DownloadManager = new DownloadManagerService(dbPath);
        MainWindowInstance = new MainWindow(DownloadManager);
        MainWindowInstance.Activate();
    }
}
