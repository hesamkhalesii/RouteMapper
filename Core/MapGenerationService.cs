using RouteMapper.Infrastructure;
using RouteMapper.Models;

namespace RouteMapper.Core;

public sealed class MapGenerationService : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ProjectWatcher _watcher;
    private readonly LiveReloadServer _live;
    private readonly CancellationTokenSource _shutdown = new();
    private ProjectIndex? _index;
    private MapSnapshot? _snapshot;
    private bool _watched;
    private bool _disposed;
    public event Action<ScanOutcome>? Updated;
    public event Action<string>? Failed;
    public bool IsWatching => _watcher.IsWatching;
    public MapGenerationService(LiveReloadServer live)
    {
        _live = live;
        _watcher = new ProjectWatcher(OnWatchBatchAsync);
    }

    public async Task<ScanOutcome> ScanAsync(string folder, bool watch, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = linked.Token;
        string root = PathRules.NormalizeRoot(folder);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string? oldRoot = _index?.RootPath;
            bool oldWatch = _watched;
            try
            {
                return await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    // Subscribe before reading the initial snapshot so events during the scan are queued.
                    _watched = watch && _watcher.Start(root);
                    if (!_watched) _watcher.Stop();
                    var next = ProjectScanner.Scan(root, token);
                    return Commit(next, true, forceOutputs: true, token);
                }, token).ConfigureAwait(false);
            }
            catch
            {
                _watcher.Stop();
                _watched = !_shutdown.IsCancellationRequested && oldWatch && oldRoot is not null && _watcher.Start(oldRoot);
                _live.SetWatching(_watched);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private async Task OnWatchBatchAsync(WatchBatch batch, CancellationToken watcherToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(watcherToken, _shutdown.Token);
        var ct = linked.Token;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_index is null || !_watcher.IsCurrent(batch.Generation) ||
                !PathRules.Comparer.Equals(_index.RootPath, batch.Root)) return;
            var result = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var next = batch.FullScan ? ProjectScanner.Scan(batch.Root, ct) :
                    ProjectScanner.ApplyChanges(_index, batch.Paths, ct);
                return Commit(next, batch.FullScan, forceOutputs: false, ct);
            }, ct).ConfigureAwait(false);
            if (result.Changed) Updated?.Invoke(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Failed?.Invoke("خطا در به‌روزرسانی خودکار: " + ex.Message);
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> SetWatchingAsync(bool enabled, CancellationToken ct = default)
    {
        if (!enabled) _watcher.Stop(); // Cancel an ongoing automatic scan immediately.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!enabled || _index is null)
            {
                _watcher.Stop(); _watched = false; _live.SetWatching(false);
                return !enabled || _index is null;
            }
            _watched = _watcher.Start(_index.RootPath);
            _live.SetWatching(_watched);
            if (!_watched) return false;
            // Reconcile exactly once when monitoring was disabled and may have missed changes.
            await Task.Run(() =>
            {
                var next = ProjectScanner.Scan(_index.RootPath, linked.Token);
                var outcome = Commit(next, true, false, linked.Token);
                if (outcome.Changed) Updated?.Invoke(outcome);
            }, linked.Token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    private ScanOutcome Commit(ProjectIndex next, bool fullScan, bool forceOutputs, CancellationToken ct)
    {
        var current = _snapshot;
        bool sameProject = _index is not null && current is not null && PathRules.Comparer.Equals(_index.RootPath, next.RootPath);
        MapDelta? delta = sameProject ? ProjectScanner.Diff(_index!, next, current!.Revision + 1) : null;
        bool changed = !sameProject || delta!.Entries.Length > 0 || delta.Removed.Length > 0;
        var snapshot = changed ? next.Snapshot(sameProject ? current!.Epoch : Guid.NewGuid().ToString("N"),
            sameProject ? current!.Revision + 1 : 1) : current!;
        string htmlPath = Path.Combine(next.RootPath, "RouteMap.html");
        string mdPath = Path.Combine(next.RootPath, "RouteMap.md");
        bool structureChanged = !sameProject || changed && (delta!.Removed.Length > 0 ||
            delta.Entries.Any(e => !_index!.Entries.TryGetValue(e.RelativePath, out var old) ||
                old.IsDirectory != e.IsDirectory || old.Name != e.Name || old.RelativePath != e.RelativePath || (old.Status == "link") != (e.Status == "link") ||
                (old.Status == "unreadable") != (e.Status == "unreadable")));
        var outputs = new Dictionary<string, string>();
        if (structureChanged || forceOutputs || !File.Exists(mdPath))
            outputs[mdPath] = MarkdownMapGenerator.Generate(snapshot);
        ct.ThrowIfCancellationRequested();
        if (changed || forceOutputs || !File.Exists(htmlPath))
            outputs[htmlPath] = HtmlMapGenerator.Generate(snapshot, _live.Port, _watched);
        ct.ThrowIfCancellationRequested();
        if (outputs.Count > 0) AtomicOutput.Write(outputs, ct);
        _index = next;
        _snapshot = snapshot;
        // Publication is after successful disk commit only. No-op batches never publish an SSE delta.
        if (changed) _live.Publish(snapshot, delta, _watched);
        else if (forceOutputs) _live.SetWatching(_watched);
        if (changed || forceOutputs) AppLog.Info($"{(fullScan ? "Full" : "Incremental")} scan: {next.RootPath}, visited={next.VisitedEntries}, revision={snapshot.Revision}");
        return new(next.RootPath, htmlPath, mdPath, snapshot, changed, fullScan, next.VisitedEntries);
    }

    public static bool GenerateAll(string folder, out string htmlPath, out string mdPath, out string error, int livePort = 0)
    {
        htmlPath = mdPath = error = "";
        try
        {
            var index = ProjectScanner.Scan(folder);
            var snapshot = index.Snapshot(Guid.NewGuid().ToString("N"), 1);
            htmlPath = Path.Combine(index.RootPath, "RouteMap.html");
            mdPath = Path.Combine(index.RootPath, "RouteMap.md");
            AtomicOutput.Write(new Dictionary<string, string>
            {
                [mdPath] = MarkdownMapGenerator.Generate(snapshot),
                [htmlPath] = HtmlMapGenerator.Generate(snapshot, livePort, false)
            }, CancellationToken.None);
            return true;
        }
        catch (Exception ex) { AppLog.Error("CLI scan failed.", ex); error = ex.Message; return false; }
    }

    public async Task StopAsync()
    {
        Dispose();
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown.Cancel();
        _watcher.Dispose();
        // A running commit is allowed to finish; never dispose the semaphore under an outstanding waiter.
    }
}
