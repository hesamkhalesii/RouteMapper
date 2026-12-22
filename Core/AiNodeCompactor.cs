using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace RouteMapper.Core;

// One lazily-started parser worker per export; it receives source text only and
// never imports project code. Node is optional for C# and other built-in parsers.
public sealed class AiNodeCompactor : IDisposable
{
    private Process? _process;
    private string? _temp;
    private bool _failed;
    private string _reason = "Node.js parser unavailable";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static bool Handles(string ext) => ext is ".ts" or ".tsx" or ".mts" or ".cts" or ".vue" or ".jsx" or ".html" or ".htm" or ".scss" or ".yaml" or ".yml";
    private void Start()
    {
        if (_process is not null || _failed) return;
        _temp = Path.Combine(Path.GetTempPath(), "RouteMapper-AI-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_temp);
        string script = Path.Combine(_temp, "worker.cjs");
        using (var resource = typeof(AiNodeCompactor).Assembly.GetManifestResourceStream("RouteMapper.AiWorker.cjs")
            ?? throw new IOException("Bundled AI parser is missing."))
        using (var output = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            resource.CopyTo(output);
        var info = new ProcessStartInfo
        {
            FileName = "node", WorkingDirectory = _temp, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        info.ArgumentList.Add("--max-old-space-size=384");
        info.ArgumentList.Add(script);
        info.Environment.Remove("NODE_OPTIONS");
        info.Environment.Remove("NODE_PATH");
        var p = new Process { StartInfo = info };
        try
        {
            if (!p.Start()) throw new IOException("Node.js process did not start.");
            _process = p;
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
        }
        catch { p.Dispose(); throw; }
    }

    private JsonDocument Request(string source, string extension, string operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_failed) throw new IOException(_reason);
        Start();
        if (_process is null) throw new IOException("Node.js parser unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var input = JsonSerializer.Serialize(new { source, ext = extension, operation }, JsonOptions);
        _process.StandardInput.WriteLineAsync(input.AsMemory(), token).GetAwaiter().GetResult();
        _process.StandardInput.FlushAsync(token).GetAwaiter().GetResult();
        string line = _process.StandardOutput.ReadLineAsync(token).AsTask().GetAwaiter().GetResult()
            ?? throw new IOException("Node.js parser terminated.");
        return JsonDocument.Parse(line);
    }

    private void MarkFailed(Exception ex)
    {
        if (_failed) return;
        _failed = true;
        _reason = ex is OperationCanceledException ? "Node.js parser timed out" : "Node.js parser unavailable: " + ex.GetType().Name;
        Dispose();
        AppLog.Error("Optional AI parser unavailable.", ex);
    }

    public AiCompressionResult Compact(string source, string extension, CancellationToken ct, bool audit=false)
    {
        try
        {
            using var doc = Request(source, extension, audit?"audit":"compact", ct);
            var root = doc.RootElement;
            string? kind = root.GetProperty("kind").GetString();
            string? reason = root.TryGetProperty("reason", out var why) ? why.GetString() : null;
            if (kind == "ParserFallback") return new(source, AiCompressionKind.ParserFallback, reason);
            if (kind == "Unsupported") return new(source, AiCompressionKind.Unsupported, reason);
            string candidate = root.GetProperty("content").GetString() ?? source;
            return Encoding.UTF8.GetByteCount(candidate) < Encoding.UTF8.GetByteCount(source)
                ? new(candidate, AiCompressionKind.Compacted) : new(source, AiCompressionKind.AlreadyCompact, reason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Dispose(); throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MarkFailed(ex);
            return new(source, AiCompressionKind.ParserFallback, _reason);
        }
    }

    internal (AiMapFact[] Facts, bool Failed) Describe(string source, string extension, CancellationToken ct, bool semantic=false)
    {
        try
        {
            using var doc = Request(source, extension, semantic?"semantic":"describe", ct);
            var root = doc.RootElement;
            var facts = root.TryGetProperty("facts", out var array)
                ? array.EnumerateArray().Select(x => new AiMapFact(x.GetProperty("priority").GetInt32(), x.GetProperty("text").GetString() ?? "")).ToArray()
                : [];
            return (facts, !root.TryGetProperty("kind", out var kind) || kind.GetString() != "Map");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Dispose(); throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MarkFailed(ex);
            return ([], true);
        }
    }

    public void Dispose()
    {
        if (_process is not null)
        {
            try { if (!_process.HasExited) { _process.Kill(entireProcessTree: true); _process.WaitForExit(2000); } } catch { }
            _process.Dispose();
            _process = null;
        }
        if (_temp is not null)
        {
            try { Directory.Delete(_temp, true); } catch { }
            _temp = null;
        }
    }
}
