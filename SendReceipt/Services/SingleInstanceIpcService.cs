using System.IO;
using System.IO.Pipes;
using System.Text;
using Serilog;

namespace SendReceipt.Services;

/// <summary>
/// Single-instance Named Pipe IPC so clicking the wBox toolbar button wakes the running tray app.
/// </summary>
public sealed class SingleInstanceIpcService : IDisposable
{
    public const string MutexName = @"Global\wBoxSendToEmail_SingleInstance_Mutex_v1";
    public const string PipeName = @"wBoxSendToEmail_IPC_v1";
    public const string CommandShowLatest = "SHOW_LATEST";
    public const string CommandEodSync = "EOD_SYNC";

    private CancellationTokenSource? _cts;
    private Task? _listenTask;

    public static bool TrySignalExistingInstance(string command = CommandShowLatest)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: false);
            writer.WriteLine(command);
            writer.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void StartServer(Action<string> onCommandReceived)
    {
        if (_listenTask is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _listenTask = Task.Run(() => ListenLoopAsync(onCommandReceived, _cts.Token));
    }

    private static async Task ListenLoopAsync(Action<string> onCommandReceived, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct);

                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                string? command = await reader.ReadLineAsync(ct);
                if (!string.IsNullOrWhiteSpace(command))
                {
                    onCommandReceived(command.Trim());
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Named Pipe IPC listener encountered an error; restarting listener.");
                await Task.Delay(300, ct);
            }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
