using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RouteMapper.Core;

namespace RouteMapper.Infrastructure;

public sealed class SingleInstance : IDisposable
{
    // Same name is used by Inno Setup's AppMutex.
    public const string MutexName = "RouteMapper.SingleInstance";
    private readonly Mutex _mutex = new(false, MutexName);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _pipeName = "RouteMapper-" + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Environment.UserName + ":" + Process.GetCurrentProcess().SessionId)))[..24];
    private bool _owns;
    public bool TryAcquire()
    {
        try { _owns = _mutex.WaitOne(0); }
        catch (AbandonedMutexException) { _owns = true; }
        return _owns;
    }
    public bool Forward(string? folder)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(2000);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            writer.WriteLine(JsonSerializer.Serialize(folder));
            return true;
        }
        catch (Exception ex) { AppLog.Error("Could not forward request to active instance.", ex); return false; }
    }
    public void Listen(Action<string?> received)
    {
        _ = Task.Run(async () =>
        {
            var ct = _stop.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(ct);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(4));
                    using var reader = new StreamReader(pipe, Encoding.UTF8);
                    string? line = await reader.ReadLineAsync(timeout.Token);
                    if (line is not null && line.Length < 100000) received(JsonSerializer.Deserialize<string?>(line));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { AppLog.Error("Single-instance pipe failed.", ex); }
            }
        });
    }
    public void Dispose()
    {
        _stop.Cancel();
        if (_owns) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
