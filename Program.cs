using System.Windows.Forms;
using System.Diagnostics;
using RouteMapper.Core;
using RouteMapper.Infrastructure;
using RouteMapper.UI;

namespace RouteMapper;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string? directFolder = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (directFolder is not null)
        {
            try
            {
                directFolder = PathRules.NormalizeRoot(directFolder);
                if (!Directory.Exists(directFolder)) throw new DirectoryNotFoundException(directFolder);
            }
            catch (Exception ex)
            {
                AppLog.Error("Invalid CLI folder.", ex);
                MessageBox.Show("مسیر پوشه معتبر نیست.", "RouteMapper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 2;
            }
        }
        using var instance = new SingleInstance();
        if (!instance.TryAcquire())
        {
            bool startupRequest = args.Any(a => a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
            if (startupRequest && directFolder is null)
                return 0; // Do not open the already-running panel during Windows startup.
            if (instance.Forward(directFolder)) return 0;
            MessageBox.Show("RouteMapper در حال اجرا یا اسکن است. کمی صبر کنید و دوباره تلاش کنید.", "RouteMapper");
            return 3;
        }
        if (directFolder is not null)
        {
            if (!MapGenerationService.GenerateAll(directFolder, out string html, out _, out string error))
            {
                MessageBox.Show("خطا در اسکن: " + error, "RouteMapper", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            try { Process.Start(new ProcessStartInfo { FileName = html, UseShellExecute = true }); }
            catch (Exception ex) { AppLog.Error("Opening HTML failed.", ex); MessageBox.Show("نقشه ساخته شد: " + html); }
            return 0;
        }
        bool startup = args.Any(a => a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => { AppLog.Error("UI exception.", e.Exception); MessageBox.Show("خطا: " + e.Exception.Message, "RouteMapper"); };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Error("Unhandled exception.", e.ExceptionObject as Exception);
        using var form = new MainForm(startup);
        // Ensure the handle exists on the UI thread before background IPC can marshal requests.
        _ = form.Handle;
        instance.Listen(form.ReceiveInstanceRequest);
        Application.Run(form);
        return 0;
    }
}
