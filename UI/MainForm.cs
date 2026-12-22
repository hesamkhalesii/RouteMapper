using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using RouteMapper.Core;
using RouteMapper.Infrastructure;
using RouteMapper.Models;

namespace RouteMapper.UI;

public class MainForm : Form
{
    private readonly AppSettings _settings = SettingsService.Load();
    private readonly DoubleF10Hook _hook = new();
    private readonly LiveReloadServer _liveServer = new();
    private readonly MapGenerationService _engine;
    private readonly NotifyIcon _tray;
    private readonly bool _startedFromWindows;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _scanCancellation;
    private TextBox _txtFolder = null!;
    private Label _lblStatus = null!, _lblInfo = null!;
    private Button _btnToggle = null!, _btnScan = null!, _btnBrowse = null!, _btnCancel = null!;
    private CheckBox _chkAutoStart = null!, _chkWatcher = null!;
    private ProgressBar _progress = null!;
    private PathPromptForm? _prompt;
    private bool _exiting, _loading = true, _busy, _watchChanging;
    private string? _queuedFolder;
    private Task<bool>? _activeScanTask;

    public MainForm(bool startedFromWindows)
    {
        _startedFromWindows = startedFromWindows;
        _engine = new MapGenerationService(_liveServer);
        Text = "RouteMapper - Control Panel";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Color.FromArgb(24, 24, 24);
        ForeColor = Color.FromArgb(212, 212, 212);
        Font = new Font("Segoe UI", 10f);
        ClientSize = new Size(660, 405);
        BuildUI();
        _tray = new NotifyIcon { Icon = SystemIcons.Application, Visible = true, ContextMenuStrip = BuildTrayMenu() };
        _tray.DoubleClick += (_, _) => ShowPanel();
        _liveServer.Start();
        _liveServer.CopyFileToClipboardAsync = CopyFileToClipboardAsync;
        _engine.Updated += result => Post(() => _lblInfo.Text =
            $"به‌روزرسانی {(result.FullScan ? "بازسازی" : "افزایشی")}: {DateTime.Now:HH:mm:ss} — {result.VisitedEntries} مسیر بررسی شد.");
        _engine.Failed += message => Post(() => _lblInfo.Text = message);
        _hook.DoubleF10Pressed += () => Post(ShowPrompt);
        _txtFolder.Text = _settings.LastFolder ?? "";
        _chkWatcher.Checked = _settings.WatchFolder;
        _chkAutoStart.Checked = StartupManager.IsEnabled();
        _settings.AutoStart = _chkAutoStart.Checked;
        _loading = false;
        if (_settings.IsEnabled && !_hook.Start())
        {
            AppLog.Error("Global F10 hook failed to start.");
            _lblInfo.Text = "فعال‌سازی F10 ناموفق بود. دوباره تلاش کنید.";
        }
        UpdateStatusUI(); // Persisted F10 state is restored on both normal launch and Windows startup.
        if (_startedFromWindows) { WindowState = FormWindowState.Minimized; ShowInTaskbar = false; }
        Shown += async (_, _) =>
        {
            if (_startedFromWindows) Hide();
            if (_settings.WatchFolder && !string.IsNullOrWhiteSpace(_settings.LastFolder) && Directory.Exists(_settings.LastFolder))
                await ScanFolderAsync(_settings.LastFolder, openBrowser: false, showErrors: false);
        };
    }

    private Button MakeButton(string text, int x, int y, int width, Color? color = null) =>
        new() { Text = text, Location = new Point(x,y), Size = new Size(width,38),
            FlatStyle = FlatStyle.Flat, BackColor = color ?? Color.FromArgb(45,49,56), ForeColor = Color.White, Cursor = Cursors.Hand };
    private void BuildUI()
    {
        var title = new Label { Text = "RouteMapper — کنترل نقشه‌برداری پروژه", Font = new Font("Segoe UI", 13f, FontStyle.Bold),
            ForeColor = Color.White, Location = new Point(20,16), AutoSize = true };
        _lblStatus = new Label { Location = new Point(20,56), AutoSize = true, Font = new Font("Segoe UI",11f,FontStyle.Bold) };
        _btnToggle = MakeButton("فعال‌سازی F10",20,90,285);
        _btnToggle.Click += (_,_) => ToggleHook();
        var quick = MakeButton("پنجره سریع ورود مسیر",322,90,285);
        quick.Click += (_,_) => ShowPrompt();
        var label = new Label { Text = "مسیر پروژه:", Location = new Point(20,146), AutoSize = true };
        _txtFolder = new TextBox { Location = new Point(20,174), Width = 565, BackColor = Color.FromArgb(20,22,25), ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle };
        _btnBrowse = MakeButton("…",594,169,46);
        _btnBrowse.Size = new Size(46,31);
        _btnBrowse.Click += (_,_) =>
        {
            using var dlg = new FolderBrowserDialog();
            if (Directory.Exists(_txtFolder.Text)) dlg.SelectedPath = _txtFolder.Text;
            if (dlg.ShowDialog(this) == DialogResult.OK) _txtFolder.Text = dlg.SelectedPath;
        };
        _btnScan = MakeButton("اسکن و باز کردن نقشه HTML",20,214,285,Color.FromArgb(9,71,113));
        _btnScan.Click += async (_,_) => await ScanFolderAsync(_txtFolder.Text);
        _btnCancel = MakeButton("لغو اسکن",322,214,130,Color.FromArgb(127,29,29));
        _btnCancel.Enabled = false;
        _btnCancel.Click += (_,_) => CancelScan();
        var logs = MakeButton("مشاهده Log",464,214,143);
        logs.Click += (_,_) =>
        {
            try { Directory.CreateDirectory(AppLog.LogDirectory); Process.Start(new ProcessStartInfo { FileName = AppLog.LogDirectory, UseShellExecute = true }); }
            catch (Exception ex) { AppLog.Error("Opening log directory failed.", ex); _lblInfo.Text = "باز کردن پوشه Log ناموفق بود."; }
        };
        _chkAutoStart = new CheckBox { Text = "اجرای خودکار با ویندوز (Startup)", Location = new Point(20,270), AutoSize = true };
        _chkAutoStart.CheckedChanged += (_,_) =>
        {
            if (_loading) return;
            if (!StartupManager.SetEnabled(_chkAutoStart.Checked))
            {
                _loading = true; _chkAutoStart.Checked = StartupManager.IsEnabled(); _loading = false;
                _lblInfo.Text = "تغییر Startup ناموفق بود؛ Log را بررسی کنید.";
            }
            _settings.AutoStart = _chkAutoStart.Checked;
            SettingsService.Save(_settings);
        };
        _chkWatcher = new CheckBox { Text = "به‌روزرسانی افزایشی خودکار (بدون Reload صفحه)", Location = new Point(20,300), AutoSize = true };
        _chkWatcher.CheckedChanged += async (_,_) =>
        {
            if (_loading || _watchChanging) return;
            _settings.WatchFolder = _chkWatcher.Checked;
            SettingsService.Save(_settings);
            _watchChanging = true;
            bool enabling = _settings.WatchFolder;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            if (enabling) _scanCancellation = cancel;
            SetBusy(true);
            _btnCancel.Enabled = enabling;
            _lblInfo.Text = enabling ? "در حال بازسازی اولیه Watcher…" : "در حال توقف Watcher…";
            try
            {
                bool ok = await _engine.SetWatchingAsync(enabling, cancel.Token);
                if (!ok) { _lblInfo.Text = "فعال‌سازی Watcher ناموفق بود."; SetWatcherCheckbox(false); }
                else _lblInfo.Text = enabling ? "به‌روزرسانی خودکار فعال است." : "به‌روزرسانی خودکار متوقف شد.";
            }
            catch (OperationCanceledException)
            {
                if (!_exiting)
                {
                    await _engine.SetWatchingAsync(false, _lifetime.Token);
                    SetWatcherCheckbox(false);
                    _lblInfo.Text = "بازسازی Watcher لغو شد.";
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Watcher setting failed.", ex);
                if (!_exiting)
                {
                    try { await _engine.SetWatchingAsync(false, _lifetime.Token); }
                    catch (Exception stopError) { AppLog.Error("Stopping watcher after error failed.", stopError); }
                    SetWatcherCheckbox(false);
                    _lblInfo.Text = "خطا: " + ex.Message;
                }
            }
            finally
            {
                _scanCancellation = null;
                _watchChanging = false;
                if (!_exiting)
                {
                    SetBusy(false);
                    if (_queuedFolder is not null)
                    {
                        string next = _queuedFolder; _queuedFolder = null;
                        Post(() => _ = ScanFolderAsync(next));
                    }
                }
            }
        };
        _progress = new ProgressBar { Location = new Point(20,334), Size = new Size(620,7), Style = ProgressBarStyle.Marquee, Visible = false, MarqueeAnimationSpeed = 30 };
        _lblInfo = new Label { Location = new Point(20,350), Size = new Size(620,42), ForeColor = Color.FromArgb(139,148,158), Text = "آماده.", AutoEllipsis = true };
        Controls.AddRange([title,_lblStatus,_btnToggle,quick,label,_txtFolder,_btnBrowse,_btnScan,_btnCancel,logs,_chkAutoStart,_chkWatcher,_progress,_lblInfo]);
    }

    private void SetWatcherCheckbox(bool enabled)
    {
        _loading = true; _chkWatcher.Checked = enabled; _loading = false;
        _settings.WatchFolder = enabled;
        SettingsService.Save(_settings);
    }

    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("باز کردن پنل کنترل", null, (_,_) => ShowPanel());
        menu.Items.Add("اسکن سریع (پنجره مسیر)", null, (_,_) => ShowPrompt());
        menu.Items.Add("لغو اسکن جاری", null, (_,_) => CancelScan());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("خروج کامل", null, async (_,_) => await ExitApplicationAsync());
        return menu;
    }

    private void UpdateStatusUI()
    {
        bool enabled = _hook.IsActive;
        _lblStatus.Text = enabled ? "وضعیت: فعال (دوبار سریع F10)" : "وضعیت: غیرفعال (F10)";
        _lblStatus.ForeColor = enabled ? Color.FromArgb(74,222,128) : Color.FromArgb(248,113,113);
        _btnToggle.Text = enabled ? "غیرفعال‌سازی (Disable Double-F10)" : "فعال‌سازی (Enable Double-F10)";
        _btnToggle.BackColor = enabled ? Color.FromArgb(127,29,29) : Color.FromArgb(20,83,45);
        _tray.Text = enabled ? "RouteMapper — فعال (دوبار F10)" : "RouteMapper — غیرفعال";
    }

    private void ToggleHook()
    {
        if (_hook.IsActive) { _hook.Stop(); _settings.IsEnabled = false; _lblInfo.Text = "F10 غیرفعال شد."; }
        else if (_hook.Start()) { _settings.IsEnabled = true; _lblInfo.Text = "فعال شد. دو بار سریع F10 بزنید."; }
        else { AppLog.Error("Global F10 hook activation failed."); _lblInfo.Text = "نصب Hook ناموفق بود."; }
        SettingsService.Save(_settings);
        UpdateStatusUI();
    }

    private void ShowPrompt()
    {
        if (_exiting) return;
        if (_prompt is { IsDisposed: false }) { _prompt.Activate(); return; }
        _prompt = new PathPromptForm(folder => ScanFolderAsync(folder), CancelScan);
        _prompt.FormClosed += (_,_) => _prompt = null;
        _prompt.Show(); _prompt.Activate();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _btnScan.Enabled = _btnBrowse.Enabled = _txtFolder.Enabled = !busy;
        _chkWatcher.Enabled = !busy && !_watchChanging;
        _btnCancel.Enabled = busy;
        _progress.Visible = busy;
    }

    private Task<bool> ScanFolderAsync(string folder, bool openBrowser = true, bool showErrors = true)
    {
        if (_exiting) return Task.FromResult(false);
        if (_busy)
        {
            if (showErrors) _lblInfo.Text = "یک اسکن در حال اجراست؛ ابتدا آن را لغو کنید.";
            return Task.FromResult(false);
        }
        _activeScanTask = ScanCoreAsync(folder, openBrowser, showErrors);
        return _activeScanTask;
    }

    private async Task<bool> ScanCoreAsync(string folder, bool openBrowser, bool showErrors)
    {
        string normalized;
        try
        {
            if (string.IsNullOrWhiteSpace(folder)) throw new IOException("مسیر پروژه خالی است.");
            normalized = PathRules.NormalizeRoot(folder);
            if (!Directory.Exists(normalized)) throw new DirectoryNotFoundException(normalized);
        }
        catch (Exception ex)
        {
            if (showErrors) MessageBox.Show("مسیر پوشه معتبر نیست.", "RouteMapper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            AppLog.Error("Invalid scan folder.", ex);
            return false;
        }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scanCancellation = cancel;
        SetBusy(true);
        _lblInfo.Text = "در حال اسکن پروژه…";
        try
        {
            var outcome = await _engine.ScanAsync(normalized, _settings.WatchFolder, cancel.Token);
            _settings.LastFolder = normalized;
            _txtFolder.Text = normalized;
            if (_settings.WatchFolder && !_engine.IsWatching) SetWatcherCheckbox(false);
            SettingsService.Save(_settings);
            _lblInfo.Text = $"اسکن موفق: {outcome.Snapshot.Stats.Files} فایل | {( _liveServer.Port > 0 ? "Live: " + _liveServer.Port : "Offline")}";
            if (openBrowser && !_exiting)
            {
                string address = _liveServer.Port > 0
                    ? $"http://127.0.0.1:{_liveServer.Port}/view?project={outcome.Snapshot.ProjectId}"
                    : outcome.HtmlPath;
                try { Process.Start(new ProcessStartInfo { FileName = address, UseShellExecute = true }); }
                catch (Exception ex) { AppLog.Error("Opening viewer failed.", ex); _lblInfo.Text = "نقشه ساخته شد اما مرورگر باز نشد."; }
            }
            return true;
        }
        catch (OperationCanceledException) { _lblInfo.Text = "اسکن لغو شد."; return false; }
        catch (Exception ex)
        {
            AppLog.Error("Manual scan failed.", ex);
            _lblInfo.Text = "خطای اسکن: " + ex.Message;
            if (showErrors && !_exiting) MessageBox.Show(_lblInfo.Text, "RouteMapper", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            _scanCancellation = null;
            if (!_exiting)
            {
                SetBusy(false);
                if (_queuedFolder is not null)
                {
                    string next = _queuedFolder; _queuedFolder = null;
                    Post(() => _ = ScanFolderAsync(next));
                }
            }
        }
    }

    private void CancelScan()
    {
        _scanCancellation?.Cancel();
        if (_busy) _lblInfo.Text = "در حال لغو اسکن…";
    }

    private Task<bool> CopyFileToClipboardAsync(string path, CancellationToken ct)
    {
        if (_exiting || IsDisposed || !IsHandleCreated) return Task.FromResult(false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ct.Register(() => completion.TrySetResult(false));
        _ = completion.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        bool posted = Post(async () =>
        {
            bool ok = false;
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (ct.IsCancellationRequested || _exiting || !File.Exists(path)) break;
                    try
                    {
                        var files = new System.Collections.Specialized.StringCollection { path };
                        Clipboard.SetFileDropList(files);
                        // Confirm actual clipboard state rather than merely queuing a UI callback.
                        ok = Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Cast<string>()
                            .Any(p => PathRules.Comparer.Equals(p, path));
                        if (ok) break;
                    }
                    catch (Exception ex) { AppLog.Error("Clipboard attempt failed.", ex); }
                    await Task.Delay(100, ct);
                }
                if (!_exiting) _lblInfo.Text = ok ? "فایل MD در کلیپ‌بورد کپی شد." : "کپی فایل MD ناموفق بود.";
            }
            catch (OperationCanceledException) { }
            finally { completion.TrySetResult(ok); }
        });
        if (!posted) completion.TrySetResult(false);
        return completion.Task;
    }

    public void ReceiveInstanceRequest(string? folder) => Post(() =>
    {
        if (_exiting) return;
        ShowPanel();
        if (folder is null) return;
        if (_busy) { _queuedFolder = folder; CancelScan(); }
        else _ = ScanFolderAsync(folder);
    });

    private void ShowPanel()
    {
        if (_exiting) return;
        ShowInTaskbar = true; Show(); WindowState = FormWindowState.Normal; Activate();
        NativeMethods.SetForegroundWindow(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true; Hide();
            _tray.ShowBalloonTip(2000, "RouteMapper", "برنامه در System Tray فعال است؛ برای خروج کامل از منوی Tray استفاده کنید.", ToolTipIcon.Info);
            return;
        }
        if (!_exiting) { _exiting = true; _lifetime.Cancel(); _engine.Dispose(); _hook.Dispose(); _liveServer.Dispose(); _tray.Visible = false; _tray.Dispose(); }
        base.OnFormClosing(e);
    }

    private async Task ExitApplicationAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _lifetime.Cancel();
        _hook.Dispose();
        await _engine.StopAsync();
        _liveServer.Dispose();
        if (_activeScanTask is not null)
        {
            try { await _activeScanTask; } catch (Exception ex) { AppLog.Error("Shutdown awaiting scan.", ex); }
        }
        _tray.Visible = false; _tray.Dispose(); Close();
    }
    private bool Post(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return false;
        try { BeginInvoke(action); return true; }
        catch (InvalidOperationException) { return false; }
    }
}
