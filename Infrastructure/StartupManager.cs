using System.Windows.Forms;
using Microsoft.Win32;
using RouteMapper.Core;

namespace RouteMapper.Infrastructure;

public static class StartupManager
{
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "RouteMapper";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(AppName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch (Exception ex) { AppLog.Error("Read Windows Startup failed.", ex); return false; }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (key is null) return false;
                string exe = Environment.ProcessPath ?? Application.ExecutablePath;
                key.SetValue(AppName, $"\"{exe}\" --startup", RegistryValueKind.String);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
                key?.DeleteValue(AppName, false);
            }
            return IsEnabled() == enabled;
        }
        catch (Exception ex) { AppLog.Error("Set Windows Startup failed.", ex); return false; }
    }
}
