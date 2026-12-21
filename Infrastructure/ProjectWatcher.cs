using RouteMapper.Core;

namespace RouteMapper.Infrastructure;

public class ProjectWatcher : IDisposable
{
    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _timer;
    private string? _folder;
    private readonly object _lock = new();

    // پورت سرور Live که به HtmlMapGenerator تزریق می‌شود
    public int LivePort { get; set; } = 0;

    public event Action<string>? AutoRegenerated;

    public void Watch(string folder)
    {
        lock (_lock)
        {
            DisposeInternal();
            _folder = folder;
            try
            {
                _watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName
                                 | NotifyFilters.DirectoryName
                                 | NotifyFilters.LastWrite
                                 | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };

                _watcher.Changed += OnEvent;
                _watcher.Created += OnEvent;
                _watcher.Deleted += OnEvent;
                _watcher.Renamed += (s, e) =>
                {
                    if (IsOutput(e.Name) || IsOutput(e.OldName)) return;
                    Schedule();
                };

                _timer = new System.Threading.Timer(_ => Regenerate(), null, Timeout.Infinite, Timeout.Infinite);
            }
            catch { }
        }
    }

    private void OnEvent(object sender, FileSystemEventArgs e)
    {
        if (IsOutput(e.Name)) return;
        Schedule();
    }

    private static bool IsOutput(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        string fn = Path.GetFileName(name);
        return fn.Equals("RouteMap.md", StringComparison.OrdinalIgnoreCase)
            || fn.Equals("RouteMap.html", StringComparison.OrdinalIgnoreCase)
            || fn.Equals("RouteMap.txt", StringComparison.OrdinalIgnoreCase);
    }

    private void Schedule()
    {
        lock (_lock) _timer?.Change(1200, Timeout.Infinite);
    }

    private void Regenerate()
    {
        string? f;
        int port;
        lock (_lock)
        {
            f = _folder;
            port = LivePort;
        }

        if (string.IsNullOrEmpty(f)) return;

        if (MapGenerationService.GenerateAll(f, out _, out _, out _, port))
        {
            AutoRegenerated?.Invoke(f);
        }
    }

    public void Stop()
    {
        lock (_lock) DisposeInternal();
    }

    private void DisposeInternal()
    {
        _watcher?.Dispose();
        _watcher = null;
        _timer?.Dispose();
        _timer = null;
        _folder = null;
    }

    public void Dispose() => Stop();
}