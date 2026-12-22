using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RouteMapper.Core;
using RouteMapper.Models;

namespace RouteMapper.Infrastructure;

/// <summary>
/// A loopback-only Kestrel host. Each viewer has one SSE stream, carrying actual versioned
/// deltas. There is deliberately no /changes endpoint or client polling.
/// </summary>
public sealed class LiveReloadServer : IDisposable
{
    private sealed record Subscription(string ProjectId, Channel<bool> Signal);
    private sealed record KnownProject(string Root, string HtmlPath, string MarkdownPath);
    private readonly object _sync = new();
    private readonly object _hostSync = new();
    private readonly Dictionary<Guid, Subscription> _subscribers = new();
    private readonly Dictionary<string, KnownProject> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<MapDelta> _history = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly AiProjectExporter _aiExporter = new();
    // Injectable for the headless smoke test; the desktop default opens the actual committed folder.
    public Func<string, bool> ExportFolderOpener { get; set; } = OpenExportFolder;
    private int _aiExportBusy;
    private long _historyChars;
    private MapSnapshot? _current;
    private bool _watching;
    private WebApplication? _host;
    private bool _disposed;
    public int Port { get; private set; }
    public Func<string, CancellationToken, Task<bool>>? CopyFileToClipboardAsync { get; set; }
    private static readonly JsonSerializerOptions Json = HtmlMapGenerator.JsonOptions;
    private const int MaxSubscriptions = 32;
    private const int MaxKnownProjects = 32;
    private const int MaxHistory = 16;
    private const long MaxHistoryChars = 4 * 1024 * 1024;

    public bool Start(int preferredPort = 47821)
    {
        if (preferredPort is < 1 or > 65506) throw new ArgumentOutOfRangeException(nameof(preferredPort));
        lock (_hostSync)
        {
            if (_disposed) return false;
            if (_host is not null) return true;
            for (int p = preferredPort; p < preferredPort + 30; p++)
            {
                WebApplication? candidate = null;
                try
                {
                    int port = p;
                    var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
                    {
                        Args = Array.Empty<string>(),
                        ApplicationName = typeof(LiveReloadServer).Assembly.GetName().Name!,
                        ContentRootPath = AppContext.BaseDirectory,
                        EnvironmentName = Environments.Production
                    });
                    builder.Logging.ClearProviders(); // Avoid logging every request/heartbeat.
                    builder.Logging.SetMinimumLevel(LogLevel.Warning);
                    builder.Logging.AddProvider(new HostLogProvider());
                    builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(4));
                    // Same CORS behavior as the previous local server (security policy is out of scope).
                    builder.Services.AddCors(o => o.AddDefaultPolicy(policy =>
                        policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
                    builder.WebHost.ConfigureKestrel(options =>
                    {
                        options.AddServerHeader = false;
                        options.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http1);
                        options.Limits.MaxConcurrentConnections = 128;
                        options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
                        // SSE is an active response; only the bytes actually sent use the socket.
                        options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
                    });
                    var app = builder.Build();
                    candidate = app;
                    app.UseCors();
                    app.MapGet("/view", (RequestDelegate)ServeViewAsync);
                    app.MapGet("/events", (RequestDelegate)ServeEventsAsync);
                    app.MapMethods("/copy-md", new[] { "GET", "POST" }, (RequestDelegate)CopyMarkdownAsync);
                    app.MapPost("/export-ai", (RequestDelegate)ExportAiAsync);
                    app.MapGet("/export-projects", (RequestDelegate)ExportProjectListAsync);
                    app.MapGet("/", (RequestDelegate)(context => WriteJsonAsync(context, StatusCodes.Status200OK,
                        new { status = "RouteMapper push-only live server", port, protocol = 3 }, context.RequestAborted)));
                    // No /changes route. Old browser tabs must be closed and their map regenerated.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    // Start off the WinForms synchronization context to avoid a UI-context deadlock.
                    Task.Run(() => app.StartAsync(timeout.Token)).GetAwaiter().GetResult();
                    _host = app;
                    Port = port;
                    AppLog.Info($"Kestrel push-only server listening on 127.0.0.1:{port}.");
                    return true;
                }
                catch (Exception ex)
                {
                    bool portInUse = IsAddressInUse(ex);
                    AppLog.Error($"Kestrel startup failed on port {p}.", ex);
                    if (candidate is not null)
                    {
                        try { Task.Run(async () => await candidate.DisposeAsync()).GetAwaiter().GetResult(); }
                        catch (Exception disposeError) { AppLog.Error("Failed to dispose unsuccessful Kestrel host.", disposeError); }
                    }
                    if (!portInUse) break; // Do not retry a non-binding configuration/runtime failure 30 times.
                }
            }
            AppLog.Error("Live server could not start; HTML remains available offline.");
            return false;
        }
    }

    private static bool IsAddressInUse(Exception exception)
    {
        for (Exception? ex = exception; ex is not null; ex = ex.InnerException)
            if (ex is AddressInUseException || ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
                return true;
        return false;
    }

    public void Publish(MapSnapshot snapshot, MapDelta? delta, bool watching)
    {
        lock (_sync)
        {
            string? oldProject = _current?.ProjectId;
            bool newEpoch = _current?.Epoch != snapshot.Epoch ||
                !StringComparer.OrdinalIgnoreCase.Equals(oldProject, snapshot.ProjectId);
            if (newEpoch)
            {
                _history.Clear();
                _historyChars = 0;
            }
            // Only keep a valid delta chain. An out-of-order publisher forces safe snapshot reconciliation.
            if (!newEpoch && delta is not null && _current is not null &&
                delta.FromRevision == _current.Revision && delta.Revision == snapshot.Revision &&
                delta.Revision > delta.FromRevision)
            {
                _history.Enqueue(delta);
                _historyChars += Weight(delta);
                // Keep the most recent delta even if it alone exceeds the history budget.
                // Its current entry data already belongs to the current snapshot.
                while (_history.Count > MaxHistory || (_history.Count > 1 && _historyChars > MaxHistoryChars))
                    _historyChars -= Weight(_history.Dequeue());
            }
            else if (!newEpoch && _current?.Revision != snapshot.Revision)
            {
                _history.Clear();
                _historyChars = 0;
            }

            bool changed = newEpoch || _current?.Revision != snapshot.Revision || _watching != watching;
            _current = snapshot;
            _watching = watching;
            _known[snapshot.ProjectId] = new(snapshot.RootPath, Path.Combine(snapshot.RootPath, "RouteMap.html"),
                Path.Combine(snapshot.RootPath, "RouteMap.md"));
            while (_known.Count > MaxKnownProjects)
                _known.Remove(_known.Keys.First(k => !StringComparer.OrdinalIgnoreCase.Equals(k, snapshot.ProjectId)));

            if (changed) SignalProjectLocked(snapshot.ProjectId);
            if (oldProject is not null && !StringComparer.OrdinalIgnoreCase.Equals(oldProject, snapshot.ProjectId))
                SignalProjectLocked(oldProject);
        }
    }

    public void SetWatching(bool watching)
    {
        lock (_sync)
        {
            if (_watching == watching) return;
            _watching = watching;
            if (_current is not null) SignalProjectLocked(_current.ProjectId);
        }
    }

    public void Unpublish()
    {
        lock (_sync)
        {
            string? project = _current?.ProjectId;
            _current = null;
            _watching = false;
            _history.Clear();
            _historyChars = 0;
            if (project is not null) SignalProjectLocked(project);
        }
    }

    private static long Weight(MapDelta delta) =>
        delta.Entries.Sum(e => (long)(e.Content?.Length ?? 0) + e.RelativePath.Length + e.Name.Length + 128) +
        delta.Removed.Sum(s => (long)s.Length);

    private void SignalProjectLocked(string project)
    {
        // Capacity 1: a slow browser cannot create an unbounded queue of full snapshots.
        // Signals are coalesced, and the next send reconciles from the last transmitted revision.
        foreach (var sub in _subscribers.Values)
            if (StringComparer.OrdinalIgnoreCase.Equals(sub.ProjectId, project))
                sub.Signal.Writer.TryWrite(true);
    }

    public MapUpdate GetUpdate(string project, string? epoch, long since)
    {
        lock (_sync)
        {
            var current = _current;
            if (current is null || !StringComparer.OrdinalIgnoreCase.Equals(current.ProjectId, project))
                return new(false, false, null, 0, false, [], [], null, null);
            if (epoch == current.Epoch && since == current.Revision)
                return new(true, _watching, current.Epoch, current.Revision, false, [], [], current.Stats,
                    current.GeneratedAt, since);
            if (epoch == current.Epoch && since >= 0 && since < current.Revision)
            {
                var deltas = _history.Where(d => d.Revision > since).ToArray();
                if (deltas.Length > 0 && deltas[0].FromRevision == since && deltas[^1].Revision == current.Revision &&
                    deltas.Zip(deltas.Skip(1), (a, b) => a.Revision == b.FromRevision).All(x => x))
                {
                    // In the usual case (one edited file), send the one delta by reference.
                    if (deltas.Length == 1)
                        return new(true, _watching, current.Epoch, current.Revision, false,
                            deltas[0].Entries, deltas[0].Removed, current.Stats, current.GeneratedAt, since);
                    var entries = new Dictionary<string, MapEntry>(PathRules.Comparer);
                    var removed = new HashSet<string>(PathRules.Comparer);
                    foreach (var d in deltas)
                    {
                        foreach (var r in d.Removed) { entries.Remove(r); removed.Add(r); }
                        foreach (var e in d.Entries) { removed.Remove(e.RelativePath); entries[e.RelativePath] = e; }
                    }
                    return new(true, _watching, current.Epoch, current.Revision, false,
                        entries.Values.ToArray(), removed.ToArray(), current.Stats, current.GeneratedAt, since);
                }
            }
            // Only reconnect, project/epoch switch, missing history or slow consumer requires a cached snapshot.
            return new(true, _watching, current.Epoch, current.Revision, true, current.Entries, [],
                current.Stats, current.GeneratedAt);
        }
    }

    private async Task ServeEventsAsync(HttpContext context)
    {
        if (context.Request.Query["v"].ToString() != "3")
        {
            // HTTP 204 tells legacy EventSource clients not to reconnect. Their obsolete polling
            // scripts must be closed by the user; no legacy stream should be kept running.
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        string project = context.Request.Query["project"].ToString();
        if (string.IsNullOrWhiteSpace(project))
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { ok = false }, context.RequestAborted);
            return;
        }

        string? epoch = context.Request.Query["epoch"].ToString();
        long since = long.TryParse(context.Request.Query["since"].ToString(), out long revision) ? revision : -1;
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            AllowSynchronousContinuations = false
        });
        // Register before reading the initial state, under the same lock used by Publish.
        // Thus a publish between the HTTP handshake and first frame can never be lost.
        bool registered;
        lock (_sync)
        {
            registered = !_stop.IsCancellationRequested && _subscribers.Count < MaxSubscriptions;
            if (registered) _subscribers.Add(id, new(project, channel));
        }
        if (!registered)
        {
            await WriteJsonAsync(context, StatusCodes.Status503ServiceUnavailable, new { ok = false, reason = "Live stream limit" },
                context.RequestAborted);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stop.Token);
        var ct = linked.Token;
        var response = context.Response;
        try
        {
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers["Cache-Control"] = "no-cache, no-store, no-transform";
            response.Headers["X-Accel-Buffering"] = "no";
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await response.StartAsync(ct).ConfigureAwait(false);

            bool? lastActive = null;
            bool lastWatching = false;
            async Task SendCurrentAsync()
            {
                var update = GetUpdate(project, epoch, since);
                if (lastActive == update.Active && lastWatching == update.Watching &&
                    (!update.Active || (update.Epoch == epoch && update.Revision == since && !update.Full))) return;

                await WriteFrameAsync(response, new("update", project, update), ct).ConfigureAwait(false);
                // Cursor advances only after the actual SSE frame has been flushed.
                if (update.Active) { epoch = update.Epoch; since = update.Revision; }
                lastActive = update.Active;
                lastWatching = update.Watching;
            }

            AppLog.Info($"SSE connected: {project} ({id:N}).");
            await SendCurrentAsync().ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                bool signaled;
                try { signaled = await channel.Reader.WaitToReadAsync(heartbeat.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Heartbeat is a frame inside the existing stream, NOT another HTTP request.
                    await WriteFrameAsync(response, new("heartbeat", project), ct).ConfigureAwait(false);
                    continue;
                }
                if (!signaled) break;
                while (channel.Reader.TryRead(out _)) { }
                await SendCurrentAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException ex) { AppLog.Error($"SSE write timed out: {project}.", ex); context.Abort(); }
        catch (IOException) { /* Browser closed the connection. */ }
        catch (Exception ex) { AppLog.Error($"SSE stream failed: {project}.", ex); context.Abort(); }
        finally
        {
            lock (_sync) _subscribers.Remove(id);
            channel.Writer.TryComplete();
            AppLog.Info($"SSE disconnected: {project} ({id:N}).");
        }
    }

    private static async Task WriteFrameAsync(HttpResponse response, MapPushMessage message, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        // Let Kestrel handle chunked encoding/framing. Stream JSON directly to avoid duplicate large byte buffers.
        await response.Body.WriteAsync("data: "u8.ToArray().AsMemory(), token).ConfigureAwait(false);
        await JsonSerializer.SerializeAsync(response.Body, message, Json, token).ConfigureAwait(false);
        await response.Body.WriteAsync("\n\n"u8.ToArray().AsMemory(), token).ConfigureAwait(false);
        await response.Body.FlushAsync(token).ConfigureAwait(false);
    }

    private KnownProject? FindKnown(string project)
    {
        lock (_sync) return _known.TryGetValue(project, out var item) ? item : null;
    }

    private async Task ServeViewAsync(HttpContext context)
    {
        var known = FindKnown(context.Request.Query["project"].ToString());
        if (known is null || !File.Exists(known.HtmlPath))
        {
            await WriteJsonAsync(context, StatusCodes.Status404NotFound, new { ok = false }, context.RequestAborted);
            return;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stop.Token);
        try
        {
            // Share Delete so the scanner can publish atomically while Kestrel streams the previous file handle.
            await using var file = new FileStream(known.HtmlPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.ContentLength = file.Length;
            await file.CopyToAsync(context.Response.Body, 65536, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error("Serving RouteMap.html failed.", ex);
            if (!context.Response.HasStarted)
                await WriteJsonAsync(context, StatusCodes.Status500InternalServerError, new { ok = false }, context.RequestAborted);
            else context.Abort();
        }
    }

    private async Task ExportProjectListAsync(HttpContext context)
    {
        string current=context.Request.Query["project"].ToString();
        string origin=context.Request.Headers["Origin"].ToString();
        if ((origin.Length>0&&!origin.Equals($"http://127.0.0.1:{Port}",StringComparison.OrdinalIgnoreCase)&&
             !origin.Equals($"http://localhost:{Port}",StringComparison.OrdinalIgnoreCase))||
            context.Request.Headers["Sec-Fetch-Site"].ToString()=="cross-site")
        {await WriteJsonAsync(context,403,new {ok=false},context.RequestAborted);return;}
        if(FindKnown(current) is null){await WriteJsonAsync(context,404,new {ok=false},context.RequestAborted);return;}
        object[] projects;
        lock (_sync)
            projects=_known.Where(x=>!StringComparer.OrdinalIgnoreCase.Equals(x.Key,current))
                .Select(x=>(object)new { id=x.Key, name=Path.GetFileName(x.Value.Root), root=x.Value.Root }).ToArray();
        await WriteJsonAsync(context,200,new {projects},context.RequestAborted);
    }

    private async Task ExportAiAsync(HttpContext context)
    {
        var request = context.Request;
        // New disk-writing endpoint is same-origin only; no client-supplied root/output path.
        string origin = request.Headers["Origin"].ToString();
        if ((origin.Length > 0 && !origin.Equals($"http://127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase) &&
             !origin.Equals($"http://localhost:{Port}", StringComparison.OrdinalIgnoreCase)) ||
            request.Headers["Sec-Fetch-Site"].ToString() == "cross-site")
        {
            await WriteJsonAsync(context, StatusCodes.Status403Forbidden, new { ok = false, reason = "Open the local web viewer." }, context.RequestAborted);
            return;
        }
        var known = FindKnown(request.Query["project"].ToString());
        if (known is null)
        {
            await WriteJsonAsync(context, StatusCodes.Status404NotFound, new { ok = false, reason = "Project is not registered. Scan it once." }, context.RequestAborted);
            return;
        }
        string rawCount = request.Query["targetParts"].ToString();
        int count = AiProjectExporter.DefaultTargetParts;
        if (rawCount.Length > 0 && !int.TryParse(rawCount, out count)) count = 0;
        string rawInclude = request.Query["includeRouteMap"].ToString();
        bool includeMap = false;
        if (rawInclude.Length > 0 && !bool.TryParse(rawInclude, out includeMap)) count = 0;
        bool excludeTests = false, excludeBinaryMapPaths = false, excludeGeneratedMetadata = false;
        string rawTests = request.Query["excludeTests"].ToString(), rawBinary = request.Query["excludeBinaryMapPaths"].ToString();
        if (rawTests.Length > 0 && !bool.TryParse(rawTests, out excludeTests)) count = 0;
        if (rawBinary.Length > 0 && !bool.TryParse(rawBinary, out excludeBinaryMapPaths)) count = 0;
        string rawMetadata = request.Query["excludeGeneratedMetadata"].ToString();
        if (rawMetadata.Length > 0 && !bool.TryParse(rawMetadata, out excludeGeneratedMetadata)) count = 0;
        string mode = request.Query["mode"].ToString();
        if (mode.Length == 0) mode = "source"; // legacy clients
        int sharedBudget = 90000, projectCount = 2;
        string rawBudget = request.Query["sharedBudgetBytes"].ToString(), rawProjects = request.Query["projectCount"].ToString();
        if (rawBudget.Length > 0 && !int.TryParse(rawBudget, out sharedBudget)) count = 0;
        if (rawProjects.Length > 0 && !int.TryParse(rawProjects, out projectCount)) count = 0;
        var options = new AiExportOptions(count,
            request.Query["excludeDirectories"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            request.Query["excludeExtensions"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), includeMap, excludeTests, excludeBinaryMapPaths, excludeGeneratedMetadata, mode, sharedBudget, projectCount);
        string companionId=request.Query["companionProject"].ToString();
        KnownProject? companion=null;
        if(companionId.Length>0)
        {
            companion=FindKnown(companionId);
            if(companion is null||mode is not ("map" or "semantic" or "audit")||projectCount!=2||PathRules.Comparer.Equals(companion.Root,known.Root))
            {
                await WriteJsonAsync(context,400,new {ok=false,reason="Choose a different previously scanned project and a two-project map or audit mode."},context.RequestAborted);
                return;
            }
        }
        if (!AiProjectExporter.Valid(options))
        {
            await WriteJsonAsync(context, StatusCodes.Status400BadRequest, new { ok = false, reason = "Invalid export options." }, context.RequestAborted);
            return;
        }
        if (Interlocked.CompareExchange(ref _aiExportBusy, 1, 0) != 0)
        {
            await WriteJsonAsync(context, StatusCodes.Status409Conflict, new { ok = false, reason = "An export is already running." }, context.RequestAborted);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stop.Token);
        var ct = linked.Token;
        var updates = Channel.CreateBounded<AiExportProgress>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
        });
        // Bounded progress channel avoids blocking filesystem work on a slow client.
        var worker = Task.Run(() =>
        {
            try { return companion is null ? _aiExporter.Export(known.Root, options, p => updates.Writer.TryWrite(p), ct) : _aiExporter.ExportMaps([known.Root,companion.Root],options,p=>updates.Writer.TryWrite(p),ct); }
            finally { updates.Writer.TryComplete(); }
        });
        async Task FrameAsync<T>(T frame)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await JsonSerializer.SerializeAsync(context.Response.Body, frame, Json, timeout.Token);
            await context.Response.Body.WriteAsync("\n"u8.ToArray().AsMemory(), timeout.Token);
            await context.Response.Body.FlushAsync(timeout.Token);
        }
        try
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/x-ndjson; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await context.Response.StartAsync(ct);
            await foreach (var progress in updates.Reader.ReadAllAsync(ct))
                await FrameAsync(new { type = "progress", progress });
            var result = await worker;
            bool folderOpened = false;
            if (!ct.IsCancellationRequested && result.Parts > 0)
            {
                try { folderOpened = ExportFolderOpener(result.Folder); }
                catch (Exception ex) { AppLog.Error("AI export saved; could not open folder.", ex); }
            }
            await FrameAsync(new { type = "complete", result, folderOpened });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error("AI export failed.", ex);
            if (!ct.IsCancellationRequested)
            {
                try { await FrameAsync(new { type = "error", reason = ex.Message }); }
                catch { context.Abort(); }
            }
        }
        finally
        {
            linked.Cancel();
            try { await worker; } catch { /* Observed/logged above, or request canceled. */ }
            Volatile.Write(ref _aiExportBusy, 0);
        }
    }

    private static bool OpenExportFolder(string folder)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder)) return false;
        // Only the server-generated result path is ever passed to the OS shell.
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.GetFullPath(folder),
            UseShellExecute = true,
            Verb = "open"
        });
        return true; // Shell may reuse an existing Explorer process.
    }

    private async Task CopyMarkdownAsync(HttpContext context)
    {
        string? path = FindKnown(context.Request.Query["project"].ToString())?.MarkdownPath;
        // Compatible with offline viewer. Security hardening of older copy behavior is explicitly out of scope.
        string folder = context.Request.Query["folder"].ToString();
        if (path is null && !string.IsNullOrEmpty(folder)) path = Path.Combine(folder, "RouteMap.md");
        bool copied = false;
        if (path is not null && File.Exists(path) && CopyFileToClipboardAsync is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try { copied = await CopyFileToClipboardAsync(path, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) { AppLog.Error("Clipboard request failed.", ex); }
        }
        if (!context.RequestAborted.IsCancellationRequested)
            await WriteJsonAsync(context, copied ? StatusCodes.Status200OK : StatusCodes.Status409Conflict,
                new { ok = copied }, context.RequestAborted).ConfigureAwait(false);
    }

    private static Task WriteJsonAsync<T>(HttpContext context, int status, T value, CancellationToken ct)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        return JsonSerializer.SerializeAsync(context.Response.Body, value, Json, ct);
    }

    private sealed class HostLogProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new HostLogger(categoryName);
        public void Dispose() { }
    }

    private sealed class HostLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => (int)level >= (int)LogLevel.Warning && level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) AppLog.Error($"Kestrel {level} {category} [{eventId.Id}]: {formatter(state, exception)}", exception);
        }
    }

    public void Dispose()
    {
        WebApplication? host;
        lock (_hostSync)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            host = _host;
            _host = null;
            Port = 0;
        }
        lock (_sync)
            foreach (var sub in _subscribers.Values) sub.Signal.Writer.TryComplete();
        if (host is not null)
        {
            try
            {
                Task.Run(async () =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    try { await host.StopAsync(timeout.Token).ConfigureAwait(false); }
                    finally { await host.DisposeAsync().ConfigureAwait(false); }
                }).GetAwaiter().GetResult();
            }
            catch (Exception ex) { AppLog.Error("Kestrel shutdown failed.", ex); }
        }
        // Request handlers have been canceled. Keep the token source readable even if a late handler unwinds.
    }
}
