using System.Drawing;
using System.Windows.Forms;
using RouteMapper.Infrastructure;
using RouteMapper.Core;

namespace RouteMapper.UI;

public class PathPromptForm : Form
{
    private readonly TextBox _txt;
    private readonly Label _lblErr;
    private readonly Func<string, Task<bool>> _onFolder;
    private readonly Action _cancel;
    private bool _busy;

    public PathPromptForm(Func<string, Task<bool>> onFolder, Action cancel)
    {
        _onFolder = onFolder; _cancel = cancel;
        Text = "RouteMapper Prompt";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(30,32,36);
        Size = new Size(620,155);
        KeyPreview = true;
        var title = new Label { Text = "RouteMapper — مسیر فولدر پروژه را وارد کنید و Enter بزنید",
            ForeColor = Color.White, Font = new Font("Segoe UI",10.5f,FontStyle.Bold), Location = new Point(18,14), AutoSize = true };
        _txt = new TextBox { Location = new Point(18,46), Width = 584, Font = new Font("Consolas",11.5f),
            BackColor = Color.FromArgb(20,22,25), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
        _lblErr = new Label { Location = new Point(18,82), Width = 584, Height = 30, ForeColor = Color.FromArgb(248,81,73), Font = new Font("Segoe UI",9.5f) };
        var hint = new Label { Text = "Enter = اسکن | Esc = بستن یا لغو اسکن", ForeColor = Color.FromArgb(139,148,158),
            Font = new Font("Segoe UI",9f), Location = new Point(18,118), AutoSize = true };
        Controls.AddRange([title,_txt,_lblErr,hint]);
        Shown += (_,_) =>
        {
            NativeMethods.SetForegroundWindow(Handle);
            try
            {
                if (Clipboard.ContainsText())
                {
                    string clip = Clipboard.GetText().Trim().Trim('"');
                    if (Directory.Exists(clip)) _txt.Text = clip;
                }
            }
            catch (Exception ex) { AppLog.Error("Read prompt clipboard failed.", ex); }
            _txt.Focus(); _txt.SelectAll();
        };
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            if (_busy) { _cancel(); _lblErr.Text = "در حال لغو…"; }
            else Close();
            return true;
        }
        if (keyData == Keys.Enter) { _ = SubmitAsync(); return true; }
        return base.ProcessCmdKey(ref msg,keyData);
    }

    private async Task SubmitAsync()
    {
        if (_busy) return;
        string path = _txt.Text.Trim().Trim('"');
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) { _lblErr.Text = "مسیر معتبر نیست."; return; }
        _busy = true; _txt.Enabled = false; Cursor = Cursors.WaitCursor;
        _lblErr.Text = "در حال اسکن…";
        bool ok = false;
        try { ok = await _onFolder(path); }
        catch (Exception ex) { AppLog.Error("Prompt scan failed.", ex); }
        finally { _busy = false; if (!IsDisposed) { _txt.Enabled = true; Cursor = Cursors.Default; } }
        if (IsDisposed) return;
        if (ok) Close(); else { _lblErr.Text = "اسکن لغو شد یا ناموفق بود."; _txt.Focus(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.FromArgb(75,85,99),1);
        e.Graphics.DrawRectangle(pen,0,0,Width-1,Height-1);
    }
}
