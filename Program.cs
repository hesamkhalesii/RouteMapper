using System.Diagnostics;
using System.Windows.Forms;
using RouteMapper.Core;
using RouteMapper.UI;

namespace RouteMapper;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // حالت CLI: RouteMapper.exe "E:\Path\To\Folder"
        string? directFolder = args.FirstOrDefault(a => Directory.Exists(a));
        if (!string.IsNullOrEmpty(directFolder))
        {
            if (MapGenerationService.GenerateAll(directFolder, out string htmlPath, out _, out _))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = htmlPath,
                        UseShellExecute = true
                    });
                }
                catch { }
            }
            return;
        }

        bool startedFromWindows = args.Any(a =>
            a.Equals("--startup", StringComparison.OrdinalIgnoreCase));

        Application.Run(new MainForm(startedFromWindows));
    }
}