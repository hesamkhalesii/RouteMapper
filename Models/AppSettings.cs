namespace RouteMapper.Models;

public class AppSettings
{
    // پیش‌فرض غیرفعال است تا کاربر خودش دکمه فعال‌سازی را بزند
    public bool IsEnabled { get; set; } = false;
    public bool AutoStart { get; set; } = false;
    public bool WatchFolder { get; set; } = true;
    public string? LastFolder { get; set; }
}