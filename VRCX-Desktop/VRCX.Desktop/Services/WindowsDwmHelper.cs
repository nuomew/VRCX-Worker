using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace VRCX.Desktop.Services;

/// <summary>
/// Native Windows 11 DWM integration (immersive dark frame + rounded window corners)
/// with per-HWND state caching so redundant DWM calls never cause non-client flicker.
/// </summary>
public static class WindowsDwmHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private static readonly ConcurrentDictionary<IntPtr, bool> AppliedDarkState = new();

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyModernChrome(Window window, bool isDark)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var handle = window.TryGetPlatformHandle();
            if (handle == null || handle.Handle == IntPtr.Zero) return;

            if (AppliedDarkState.TryGetValue(handle.Handle, out bool prevDark) && prevDark == isDark)
            {
                return;
            }

            int dark = isDark ? 1 : 0;
            DwmSetWindowAttribute(handle.Handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

            int round = DwmwcpRound;
            DwmSetWindowAttribute(handle.Handle, DwmwaWindowCornerPreference, ref round, sizeof(int));

            AppliedDarkState[handle.Handle] = isDark;
        }
        catch
        {
            // Older Windows builds ignore unsupported DWM attributes gracefully
        }
    }

    public static void ReleaseWindowState(Window window)
    {
        try
        {
            var handle = window.TryGetPlatformHandle();
            if (handle != null && handle.Handle != IntPtr.Zero)
            {
                AppliedDarkState.TryRemove(handle.Handle, out _);
            }
        }
        catch { /* ignore */ }
    }
}
