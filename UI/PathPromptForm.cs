using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using RouteMapper.Core;
using RouteMapper.Infrastructure;

namespace RouteMapper.UI;

public class PathPromptForm : Form
{
    private readonly TextBox _txt;
    private readonly Label _lblErr;
    private readonly Func<string, bool> _onFolder;

    public PathPromptForm(Func<string, bool> onFolder)
    {
        _onFolder = onFolder;

        Text = "RouteMapper Prompt";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(30, 32, 36);
        Size = new Size(620, 155);
        KeyPreview = true;

        var title = new Label
        {
            Text = "RouteMapper — مسیر فولدر پروژه را وارد کنید و Enter بزنید",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
            Location = new Point(18, 14),
            AutoSize = true
        };

        _txt = new TextBox
        {
            Location = new Point(18, 46),
            Width = 584,
            Font = new Font("Consolas", 11.5f),
            BackColor = Color.FromArgb(20, 22, 25),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };

        _lblErr = new Label
        {
            Location = new Point(18, 82),
            Width = 584,
            Height = 22,
            ForeColor = Color.FromArgb(248, 81, 73),
            Font = new Font("Segoe UI", 9.5f)
        };

        var hint = new Label
        {
            Text = "Esc = بستن  |  تریگر: دوبار سریع F10 (وقتی Enable فعال باشد)",
            ForeColor = Color.FromArgb(139, 148, 158),
            Font = new Font("Segoe UI", 9f),
            Location = new Point(18, 118),
            AutoSize = true
        };

        Controls.AddRange(new Control[] { title, _txt, _lblErr, hint });

        Shown += (s, e) =>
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
            catch { }
            _txt.Focus();
            _txt.SelectAll();
        };

        _txt.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Submit(); }
            else if (e.KeyCode == Keys.Escape) Close();
        };
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        if (keyData == Keys.Enter) { Submit(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void Submit()
    {
        string path = _txt.Text.Trim().Trim('"');
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            _lblErr.Text = "مسیر معتبر نیست.";
            return;
        }
        Cursor = Cursors.WaitCursor;
        bool ok = _onFolder(path);
        if (ok) Close();
        else
        {
            Cursor = Cursors.Default;
            _lblErr.Text = "خطا در اسکن پروژه.";
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.FromArgb(75, 85, 99), 1);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}