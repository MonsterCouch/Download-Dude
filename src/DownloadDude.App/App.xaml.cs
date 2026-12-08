using DownloadDude.Core.Models;
using DownloadDude.Core.Orchestration;
using Microsoft.UI.Xaml;

namespace DownloadDude.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\DownloadDude.SingleInstance.v1";
    private Mutex? _singleInstanceMutex;

    public static DownloadManagerService DownloadManager { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance is already running — tell it to come to the front and exit cleanly
            try
            {
                NamedPipeIpcClient.SendAsync(new IpcRequest { Action = "focus" }, timeoutMs: 1500)
                    .GetAwaiter().GetResult();
            }
            catch { /* ignore */ }

            _singleInstanceMutex.Dispose();
            Environment.Exit(0);
            return;
        }

        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DownloadDude");
        Directory.CreateDirectory(dataDir);

        // Persist our executable path so DownloadDude.NativeHost can always auto-launch us on demand
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
                File.WriteAllText(Path.Combine(dataDir, "app-path.txt"), exePath);
        }
        catch { /* ignore */ }

        var dbPath = Path.Combine(dataDir, "downloaddude.db");
        DownloadManager = new DownloadManagerService(dbPath);
        MainWindowInstance = new MainWindow(DownloadManager);
        MainWindowInstance.Closed += (_, _) =>
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        };
        MainWindowInstance.Activate();
    }
}
