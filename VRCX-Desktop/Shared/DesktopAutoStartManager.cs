using System;
using System.IO;
using Microsoft.Win32;

namespace VRCX.Desktop.Shared;

/// <summary>
/// Manages per-user Windows startup registration (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`)
/// strictly for the ultra-lightweight built-in `VRCX.SyncPlugin.exe` (never auto-starting WebView2).
/// </summary>
public static class DesktopAutoStartManager
{
    public const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunRegistryValueName = "VRCX.SyncPlugin";

    public static string BuildAutoStartCommand(string pluginExePath)
    {
        string normalized = Path.GetFullPath(pluginExePath);
        return $"\"{normalized}\" --autostart --background";
    }

    public static bool IsPluginAutoStartRegistered()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            return key?.GetValue(RunRegistryValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetPluginAutoStart(bool enabled, string? pluginExePath = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            if (enabled)
            {
                string? targetExe = !string.IsNullOrWhiteSpace(pluginExePath)
                    ? pluginExePath
                    : Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(targetExe))
                {
                    return false;
                }
                using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
                if (key == null)
                {
                    return false;
                }
                key.SetValue(RunRegistryValueName, BuildAutoStartCommand(targetExe));
                return true;
            }

            using RegistryKey? openKey = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (openKey == null)
            {
                return true;
            }
            openKey.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
