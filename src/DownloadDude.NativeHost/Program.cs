using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DownloadDude.Core.Models;
using DownloadDude.Core.Orchestration;

namespace DownloadDude.NativeHost;

internal static class Program
{
    private static async Task<int> Main()
    {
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

                response = await ForwardToDesktopAppAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response = new IpcResponse { Ok = false, Message = ex.Message };
            }

            await WriteNativeMessageAsync(stdout, response).ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<IpcResponse> ForwardToDesktopAppAsync(IpcRequest request)
    {
        try
        {
            return await NamedPipeIpcClient.SendAsync(request, timeoutMs: 1200).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // For passive pings or background stream sniffs, don't force-launch the desktop window
            if (request.Action is "ping" or "sniffed_media")
            {
                return new IpcResponse { Ok = false, Message = "DownloadDude desktop app is not running." };
            }

            // Auto-launch DownloadDude.App and retry connecting to its Named Pipe
            if (!TryLaunchDesktopApp())
            {
                return new IpcResponse { Ok = false, Message = "DownloadDude is not running and executable was not found." };
            }

            for (int i = 0; i < 15; i++)
            {
                await Task.Delay(350).ConfigureAwait(false);
                try
                {
                    return await NamedPipeIpcClient.SendAsync(request, timeoutMs: 1000).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Still starting up
                }
            }

            return new IpcResponse { Ok = false, Message = "Timed out waiting for DownloadDude to start." };
        }
    }

    private static bool TryLaunchDesktopApp()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "DownloadDude.App.exe")
        };

        // Dev tree fallback: walk up to find src\DownloadDude.App\bin\...
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 7 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "src", "DownloadDude.App", "bin", "x64", "Release", "net9.0-windows10.0.26100.0", "DownloadDude.App.exe"));
            candidates.Add(Path.Combine(dir.FullName, "src", "DownloadDude.App", "bin", "x64", "Debug", "net9.0-windows10.0.26100.0", "DownloadDude.App.exe"));
            dir = dir.Parent;
        }

        var exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null) return false;

        Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        });
        return true;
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
