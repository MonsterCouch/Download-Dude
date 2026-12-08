using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using DownloadDude.Core.Models;

namespace DownloadDude.Core.Orchestration;

public static class IpcConstants
{
    public const string PipeName = "DownloadDude.Pipe.v1";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
}

public sealed class NamedPipeIpcServer : IDisposable
{
    private readonly Func<IpcRequest, Task<IpcResponse>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listenTask;

    public NamedPipeIpcServer(Func<IpcRequest, Task<IpcResponse>> handler)
    {
        _handler = handler;
    }

    public void Start()
    {
        _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    IpcConstants.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = server;
                server = null; // ownership transferred
                _ = Task.Run(() => HandleClientAsync(connected, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                    return;

                var request = JsonSerializer.Deserialize<IpcRequest>(line, IpcConstants.JsonOptions)
                    ?? new IpcRequest { Action = "ping" };

                var response = await _handler(request).ConfigureAwait(false);
                var respJson = JsonSerializer.Serialize(response, IpcConstants.JsonOptions);
                await writer.WriteLineAsync(respJson).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try
                {
                    await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                    var errJson = JsonSerializer.Serialize(new IpcResponse { Ok = false, Message = ex.Message }, IpcConstants.JsonOptions);
                    await writer.WriteLineAsync(errJson).ConfigureAwait(false);
                }
                catch { /* ignore broken pipe */ }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

public static class NamedPipeIpcClient
{
    public static async Task<IpcResponse> SendAsync(IpcRequest request, int timeoutMs = 4000, CancellationToken ct = default)
    {
        await using var client = new NamedPipeClientStream(".", IpcConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);

        await using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        var json = JsonSerializer.Serialize(request, IpcConstants.JsonOptions);
        await writer.WriteLineAsync(json).ConfigureAwait(false);

        var respLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(respLine))
            return new IpcResponse { Ok = false, Message = "Empty response from DownloadDude." };

        return JsonSerializer.Deserialize<IpcResponse>(respLine, IpcConstants.JsonOptions)
            ?? new IpcResponse { Ok = false, Message = "Invalid response JSON." };
    }
}
