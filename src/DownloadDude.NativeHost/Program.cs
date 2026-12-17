using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DownloadDude.Core.Models;
using DownloadDude.Core.Orchestration;
using DownloadDude.Core.Utilities;

namespace DownloadDude.NativeHost;

internal static class Program
{
    private const string LaunchMutexName = @"Local\DownloadDude.AutoLaunchLock.v1";

    private static async Task<int> Main()
    {
        AppLogger.Configure("nativehost");
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();

        while (true)
        {
            var rawMessage = await ReadNativeMessageAsync(stdin).ConfigureAwait(false);
            if (rawMessage is null)
                break; // EOF — browser closed native port

            IpcResponse response;
            try
            {
                var request = JsonSerializer.Deserialize<IpcRequest>(rawMessage, IpcConstants.JsonOptions)
                    ?? new IpcRequest { Action = "ping" };

                if (request.Action is not ("ping" or "sniffed_media"))
                    AppLogger.Info("NativeHost", $"Received action={request.Action} url={request.Url} batchCount={request.BatchUrls?.Count ?? 0}");

                response = await ForwardToDesktopAppAsync(request).ConfigureAwait(false);
                if (!response.Ok && request.Action is not ("ping" or "sniffed_media"))
                    AppLogger.Warn("NativeHost", $"Action {request.Action} returned Ok=false: {response.Message}");
            }
            catch (Exception ex)
            {
                AppLogger.Error("NativeHost", "Failed processing Chrome native message", ex);
                response = new IpcResponse { Ok = false, Message = ex.Message };
            }

            await WriteNativeMessageAsync(stdout, response).ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<IpcResponse> ForwardToDesktopAppAsync(IpcRequest request)
    {
        // Fast probe so closed-app auto-launch triggers with minimal delay
        try
        {
            return await NamedPipeIpcClient.SendAsync(request, timeoutMs: 250).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Passive health pings and background stream sniffs shouldn't pop open the app unprompted
            if (request.Action is "ping" or "sniffed_media")
            {
                return new IpcResponse { Ok = false, Message = "DownloadDude desktop app is not running." };
            }

            // Coordinate concurrent Chrome triggers so only one process launches DownloadDude.App.exe
            if (!EnsureDesktopAppLaunched())
            {
                return new IpcResponse { Ok = false, Message = "DownloadDude is not running and executable was not found." };
            }

            // Wait up to ~10 seconds for WinUI 3 cold start + Named Pipe server startup
            for (int i = 0; i < 35; i++)
            {
                await Task.Delay(250).ConfigureAwait(false);
                try
                {
                    return await NamedPipeIpcClient.SendAsync(request, timeoutMs: 600).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Still initializing
                }
            }

            return new IpcResponse { Ok = false, Message = "Timed out waiting for DownloadDude to start." };
        }
    }

    private static bool EnsureDesktopAppLaunched()
    {
        using var mutex = new Mutex(false, LaunchMutexName);
        bool acquired = false;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }

        try
        {
            // If another NativeHost already started the desktop process, don't spawn a duplicate
            if (Process.GetProcessesByName("DownloadDude.App").Length > 0)
                return true;

            var exe = FindDesktopAppExecutable();
            if (exe is null)
            {
                AppLogger.Error("NativeHost", "Auto-launch failed: DownloadDude.App.exe not found.");
                return false;
            }

            AppLogger.Info("NativeHost", $"Auto-launching desktop app: {exe}");
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            });
            return true;
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static string? FindDesktopAppExecutable()
    {
        var candidates = new List<string>();

        // 1. Persisted path recorded by DownloadDude.App on its last run
        var savedPathFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DownloadDude",
            "app-path.txt");
        if (File.Exists(savedPathFile))
        {
            var saved = File.ReadAllText(savedPathFile).Trim('\uFEFF', ' ', '\t', '\r', '\n', '"');
            if (!string.IsNullOrWhiteSpace(saved))
                candidates.Add(saved);
        }

        // 2. Co-located executable
        var baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "DownloadDude.App.exe"));

        // 3. Dev tree fallback: walk up to find src\DownloadDude.App\bin\...
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 7 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "src", "DownloadDude.App", "bin", "x64", "Release", "net9.0-windows10.0.26100.0", "DownloadDude.App.exe"));
            candidates.Add(Path.Combine(dir.FullName, "src", "DownloadDude.App", "bin", "x64", "Debug", "net9.0-windows10.0.26100.0", "DownloadDude.App.exe"));
            dir = dir.Parent;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task<string?> ReadNativeMessageAsync(Stream stdin)
    {
        var lenBuf = new byte[4];
        int read = await ReadExactAsync(stdin, lenBuf).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < 4) throw new EndOfStreamException("Truncated native messaging length prefix.");

        int msgLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (msgLen <= 0 || msgLen > 8 * 1024 * 1024)
            throw new InvalidDataException($"Invalid native message length: {msgLen}");

        var payload = new byte[msgLen];
        if (await ReadExactAsync(stdin, payload).ConfigureAwait(false) < msgLen)
            throw new EndOfStreamException("Truncated native messaging payload.");

        return Encoding.UTF8.GetString(payload);
    }

    private static async Task WriteNativeMessageAsync(Stream stdout, IpcResponse response)
    {
        var json = JsonSerializer.Serialize(response, IpcConstants.JsonOptions);
        var payload = Encoding.UTF8.GetBytes(json);
        var lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);

        await stdout.WriteAsync(lenBuf).ConfigureAwait(false);
        await stdout.WriteAsync(payload).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total)).ConfigureAwait(false);
            if (n == 0) return total;
            total += n;
        }
        return total;
    }
}
