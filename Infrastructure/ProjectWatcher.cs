using RouteMapper.Core;

namespace RouteMapper.Infrastructure;

public sealed record WatchBatch(string Root, long Generation, string[] Paths, bool FullScan);

public sealed class ProjectWatcher : IDisposable
{
    private sealed class Session
    {
        public readonly object Sync = new();
        public readonly Dictionary<string, string> Paths = new(PathRules.Comparer);
        public readonly SemaphoreSlim Signal = new(0, 1);
        public readonly CancellationTokenSource Stop = new();
        public readonly string Root;
        public readonly long Generation;
        public FileSystemWatcher? Watcher;
        public bool FullScan;
        public bool Stopped;
        public Session(string root, long generation) { Root = root; Generation = generation; }
    }

    private readonly Func<WatchBatch, CancellationToken, Task> _callback;
    private readonly object _sync = new();
    private Session? _session;
    private long _generation;
    public ProjectWatcher(Func<WatchBatch, CancellationToken, Task> callback) => _callback = callback;
    public bool IsWatching { get { lock (_sync) return _session is not null; } }
    public bool IsCurrent(long generation) { lock (_sync) return _session?.Generation == generation; }

    public bool Start(string root)
    {
        root = PathRules.NormalizeRoot(root);
        lock (_sync)
        {
            if (_session is not null && PathRules.Comparer.Equals(_session.Root, root)) return true;
            StopInternal();
            var session = new Session(root, ++_generation);
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024
                };
                session.Watcher = watcher;
                watcher.Created += (_, e) => Enqueue(session, e.FullPath);
                watcher.Deleted += (_, e) => Enqueue(session, e.FullPath);
                watcher.Changed += (sender, e) =>
                {
                    // Directory metadata changes alone must not trigger subtree scans.
                    if (!PathRules.TryRelative(session.Root, e.FullPath, out _) || Directory.Exists(e.FullPath)) return;
                    Enqueue(session, e.FullPath);
                };
                watcher.Renamed += (_, e) => { Enqueue(session, e.OldFullPath); Enqueue(session, e.FullPath); };
                watcher.Error += (_, e) =>
                {
                    AppLog.Error("FileSystemWatcher error; scheduling reconciliation.", e.GetException());
                    EnqueueFull(session);
                };
                _session = session;
                watcher.EnableRaisingEvents = true;
                _ = Task.Run(() => WorkerAsync(session));
                return true;
            }
            catch (Exception ex)
            {
                _session = null;
                session.Watcher?.Dispose();
                lock (session.Sync) { session.Stopped = true; session.Stop.Dispose(); session.Signal.Dispose(); }
                AppLog.Error("Cannot start FileSystemWatcher: " + root, ex);
                return false;
            }
        }
    }

    private static void Signal(Session session)
    {
        if (session.Signal.CurrentCount == 0) session.Signal.Release();
    }

    private static void Enqueue(Session session, string fullPath)
    {
        try
        {
            if (!PathRules.TryRelative(session.Root, fullPath, out string relative)) return;
            lock (session.Sync)
            {
                if (session.Stopped || session.Stop.IsCancellationRequested) return;
                if (!session.FullScan) session.Paths[relative] = relative;
                if (!session.FullScan && session.Paths.Count > 4096)
                {
                    session.Paths.Clear();
                    session.FullScan = true; // bounded queue: recover with a single reconciliation.
                }
                Signal(session);
            }
        }
        catch (Exception ex) { AppLog.Error("Invalid watcher event.", ex); }
    }

    private static void EnqueueFull(Session session)
    {
        lock (session.Sync)
        {
            if (session.Stopped || session.Stop.IsCancellationRequested) return;
            session.FullScan = true;
            session.Paths.Clear();
            Signal(session);
        }
    }

    private async Task WorkerAsync(Session session)
    {
        var ct = session.Stop.Token;
        try
        {
            while (true)
            {
                await session.Signal.WaitAsync(ct);
                await Task.Delay(500, ct); // finite coalescing window; continuous edits cannot starve the worker.
                WatchBatch batch;
                lock (session.Sync)
                {
                    batch = new(session.Root, session.Generation, session.Paths.Values.ToArray(), session.FullScan);
                    session.Paths.Clear();
                    session.FullScan = false;
                }
                if (!batch.FullScan && batch.Paths.Length == 0) continue;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try { await _callback(batch, ct); break; }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        AppLog.Error($"Incremental scan failed (attempt {attempt + 1}).", ex);
                        if (attempt < 2) await Task.Delay(700 * (attempt + 1), ct);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Error("Watcher worker stopped.", ex); }
        finally
        {
            // Callback delegates may still be unwinding; do not dispose synchronization
            // primitives until the worker has stopped and no events can enqueue.
            lock (session.Sync) { session.Stopped = true; session.Signal.Dispose(); session.Stop.Dispose(); }
        }
    }

    public void Stop() { lock (_sync) StopInternal(); }

    private void StopInternal()
    {
        var old = _session;
        _session = null;
        if (old is null) return;
        lock (old.Sync) { if (!old.Stopped) old.Stop.Cancel(); }
        old.Watcher?.Dispose();
    }

    public void Dispose() => Stop();
}
