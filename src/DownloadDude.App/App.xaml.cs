using DownloadDude.Core.Models;
using DownloadDude.Core.Orchestration;
using DownloadDude.Core.Utilities;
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
        AppLogger.Configure("downloaddude");
        UnhandledException += (_, e) =>
            AppLogger.Error("App.UI", $"Unhandled WinUI exception: {e.Message}", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLogger.Error("App.Domain", $"Unhandled domain exception (terminating={e.IsTerminating})", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
            AppLogger.Error("App.Task", "Unobserved task exception", e.Exception);

        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            AppLogger.Info("App", "Second instance launched; focusing existing DownloadDude window.");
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

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
                File.WriteAllText(Path.Combine(dataDir, "app-path.txt"), exePath);
        }
        catch { /* ignore */ }

        AppLogger.Info("App", $"DownloadDude starting (PID {Environment.ProcessId}, exe={Environment.ProcessPath})");

        var dbPath = Path.Combine(dataDir, "downloaddude.db");
        DownloadManager = new DownloadManagerService(dbPath);
        MainWindowInstance = new MainWindow(DownloadManager);
        MainWindowInstance.Closed += (_, _) =>
        {
            AppLogger.Info("App", "Main window closed; shutting down.");
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        };
        MainWindowInstance.Activate();
    }
}
