using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using RouteMapper.Core;
using RouteMapper.Infrastructure;
using RouteMapper.Models;

namespace RouteMapper.UI;

public class MainForm : Form
{
    private readonly AppSettings _settings;
    private readonly DoubleF10Hook _hook = new();
    private readonly ProjectWatcher _watcher = new();
    private readonly LiveReloadServer _liveServer = new();
    private readonly NotifyIcon _tray;
    private readonly bool _startedFromWindows;

    private TextBox _txtFolder = null!;
    private Label _lblStatus = null!;
    private Button _btnToggle = null!;
    private CheckBox _chkAutoStart = null!;
    private CheckBox _chkWatcher = null!;
    private Label _lblInfo = null!;
    private PathPromptForm? _prompt;
    private bool _exiting;

    public MainForm(bool startedFromWindows)
    {
        _startedFromWindows = startedFromWindows;
        _settings = SettingsService.Load();

        Text = "RouteMapper - Control Panel";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Color.FromArgb(24, 24, 24);
        ForeColor = Color.FromArgb(212, 212, 212);
        Font = new Font("Segoe UI", 10f);
        ClientSize = new Size(620, 370);

        BuildUI();

        // راه‌اندازی سرور Live Reload روی پورت آزاد (پیش‌فرض 47821)
        _liveServer.Start(47821);
        _watcher.LivePort = _liveServer.Port;

        _hook.DoubleF10Pressed += OnDoubleF10;
        _watcher.AutoRegenerated += folder => SafeInvoke(() =>
        {
            _lblInfo.Text = $"به‌روزرسانی خودکار: {DateTime.Now:HH:mm:ss} — {folder}";
            _liveServer.NotifyReload(folder);
        });

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = BuildTrayMenu()
        };
        _tray.DoubleClick += (s, e) => ShowPanel();

        LoadSettingsIntoUI();

        if (_startedFromWindows && _settings.IsEnabled)
        {
            StartHook();
            Hide();
            WindowState = FormWindowState.Minimized;
        }
    }

    private ContextMenuStrip BuildTrayMenu()
    {
        var m = new ContextMenuStrip();
        m.Items.Add("باز کردن پنل کنترل", null, (s, e) => ShowPanel());
        m.Items.Add("اسکن سریع (پنجره مسیر)", null, (s, e) => ShowPrompt());
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("خروج کامل", null, (s, e) => ExitApplication());
        return m;
    }

    private void BuildUI()
    {
        var lblTitle = new Label
        {
            Text = "RouteMapper — کنترل نقشه‌برداری پروژه",
            Font = new Font("Segoe UI", 13f, FontStyle.Bold),
            ForeColor = Color.White,
            Location = new Point(20, 16),
            AutoSize = true
        };

        _lblStatus = new Label
        {
            Location = new Point(20, 56),
            AutoSize = true,
            Font = new Font("Segoe UI", 11f, FontStyle.Bold)
        };

        _btnToggle = new Button
        {
            Location = new Point(20, 92),
            Size = new Size(270, 42),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(45, 49, 56),
            ForeColor = Color.White,
            Cursor = Cursors.Hand
        };
        _btnToggle.FlatAppearance.BorderColor = Color.FromArgb(75, 85, 99);
        _btnToggle.Click += (s, e) => ToggleHook();

        var lblFolder = new Label
        {
            Text = "مسیر پروژه:",
            Location = new Point(20, 152),
            AutoSize = true
        };

        _txtFolder = new TextBox
        {
            Location = new Point(20, 178),
            Width = 470,
            BackColor = Color.FromArgb(20, 22, 25),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };

        var btnBrowse = new Button
        {
            Text = "...",
            Location = new Point(498, 176),
            Size = new Size(46, 28),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(45, 49, 56),
            ForeColor = Color.White
        };
        btnBrowse.Click += (s, e) =>
        {
            using var dlg = new FolderBrowserDialog();
            if (Directory.Exists(_txtFolder.Text)) dlg.SelectedPath = _txtFolder.Text;
            if (dlg.ShowDialog() == DialogResult.OK) _txtFolder.Text = dlg.SelectedPath;
        };

        var btnScan = new Button
        {
            Text = "اسکن و باز کردن نقشه HTML",
            Location = new Point(20, 214),
            Size = new Size(260, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(9, 71, 113),
            ForeColor = Color.White
        };
        btnScan.Click += (s, e) => ScanFolder(_txtFolder.Text);

        var btnQuickPrompt = new Button
        {
            Text = "پنجره سریع ورود مسیر",
            Location = new Point(292, 214),
            Size = new Size(252, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(45, 49, 56),
            ForeColor = Color.White
        };
        btnQuickPrompt.Click += (s, e) => ShowPrompt();

        _chkAutoStart = new CheckBox
        {
            Text = "اجرای خودکار با ویندوز (Startup)",
            Location = new Point(20, 270),
            AutoSize = true,
            ForeColor = Color.FromArgb(212, 212, 212)
        };
        _chkAutoStart.CheckedChanged += (s, e) =>
        {
            _settings.AutoStart = _chkAutoStart.Checked;
            StartupManager.SetEnabled(_settings.AutoStart);
            SettingsService.Save(_settings);
        };

        _chkWatcher = new CheckBox
        {
            Text = "به‌روزرسانی خودکار RouteMap.md / HTML با تغییر فایل‌ها",
            Location = new Point(20, 298),
            AutoSize = true,
            ForeColor = Color.FromArgb(212, 212, 212)
        };
        _chkWatcher.CheckedChanged += (s, e) =>
        {
            _settings.WatchFolder = _chkWatcher.Checked;
            SettingsService.Save(_settings);
            if (_settings.WatchFolder && !string.IsNullOrWhiteSpace(_settings.LastFolder) && Directory.Exists(_settings.LastFolder))
                _watcher.Watch(_settings.LastFolder);
            else
                _watcher.Stop();
        };

        _lblInfo = new Label
        {
            Location = new Point(20, 330),
            Size = new Size(580, 22),
            ForeColor = Color.FromArgb(139, 148, 158),
            Text = "آماده."
        };

        Controls.AddRange(new Control[]
        {
            lblTitle, _lblStatus, _btnToggle, lblFolder, _txtFolder,
            btnBrowse, btnScan, btnQuickPrompt, _chkAutoStart, _chkWatcher, _lblInfo
        });
    }

    private void LoadSettingsIntoUI()
    {
        _txtFolder.Text = _settings.LastFolder ?? "";
        _chkWatcher.Checked = _settings.WatchFolder;
        _chkAutoStart.Checked = StartupManager.IsEnabled();

        UpdateStatusUI();

        if (_settings.WatchFolder && !string.IsNullOrWhiteSpace(_settings.LastFolder) && Directory.Exists(_settings.LastFolder))
            _watcher.Watch(_settings.LastFolder);
    }

    private void UpdateStatusUI()
    {
        bool enabled = _hook.IsActive;
        _lblStatus.Text = enabled
            ? "وضعیت: فعال (دوبار سریع F10 کار می‌کند)"
            : "وضعیت: غیرفعال (برای فعال کردن دکمه زیر را بزنید)";
        _lblStatus.ForeColor = enabled ? Color.FromArgb(74, 222, 128) : Color.FromArgb(248, 113, 113);

        _btnToggle.Text = enabled ? "غیرفعال‌سازی (Disable Double-F10)" : "فعال‌سازی (Enable Double-F10)";
        _btnToggle.BackColor = enabled ? Color.FromArgb(127, 29, 29) : Color.FromArgb(20, 83, 45);
        _tray.Text = enabled ? "RouteMapper — فعال (دوبار F10)" : "RouteMapper — غیرفعال";
    }

    private void ToggleHook()
    {
        if (_hook.IsActive)
        {
            _hook.Stop();
            _settings.IsEnabled = false;
            _lblInfo.Text = "غیرفعال شد.";
        }
        else
        {
            if (StartHook())
            {
                _settings.IsEnabled = true;
                _lblInfo.Text = "فعال شد. حالا در هر جای ویندوز دو بار سریع F10 بزنید.";
            }
            else
            {
                MessageBox.Show("نصب هوک کیبورد ناموفق بود.", "RouteMapper", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        SettingsService.Save(_settings);
        UpdateStatusUI();
    }

    private bool StartHook()
    {
        bool ok = _hook.Start();
        UpdateStatusUI();
        return ok;
    }

    private void OnDoubleF10()
    {
        if (!_hook.IsActive) return;
        SafeInvoke(ShowPrompt);
    }

    private void ShowPrompt()
    {
        if (_prompt != null && !_prompt.IsDisposed)
        {
            _prompt.Activate();
            return;
        }
        _prompt = new PathPromptForm(ScanFolder);
        _prompt.FormClosed += (s, e) => _prompt = null;
        _prompt.Show();
        _prompt.Activate();
    }

    private bool ScanFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            MessageBox.Show("مسیر پوشه معتبر نیست.", "RouteMapper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        try
        {
            Cursor = Cursors.WaitCursor;
            if (!MapGenerationService.GenerateAll(folder, out string htmlPath, out _, out string err, _liveServer.Port))
            {
                Cursor = Cursors.Default;
                MessageBox.Show("خطا: " + err, "RouteMapper", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            _settings.LastFolder = folder;
            SettingsService.Save(_settings);
            _txtFolder.Text = folder;

            if (_settings.WatchFolder)
            {
                _watcher.LivePort = _liveServer.Port;
                _watcher.Watch(folder);
            }

            _lblInfo.Text = $"اسکن موفق: {DateTime.Now:HH:mm:ss} (Live Port: {_liveServer.Port})";
            Process.Start(new ProcessStartInfo { FileName = htmlPath, UseShellExecute = true });
            return true;
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private void ShowPanel()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        NativeMethods.SetForegroundWindow(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowBalloonTip(2000, "RouteMapper", "برنامه در System Tray فعال است. برای خروج کامل از منوی Tray استفاده کنید.", ToolTipIcon.Info);
            return;
        }
        base.OnFormClosing(e);
    }

    private void ExitApplication()
    {
        _exiting = true;
        _hook.Dispose();
        _watcher.Dispose();
        _liveServer.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        Close();
    }

    private void SafeInvoke(Action action)
    {
        if (IsHandleCreated && InvokeRequired) BeginInvoke(action);
        else action();
    }
}