using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace VRCX.Desktop.Services;

/// <summary>
/// Native Windows 11 DWM integration (immersive dark frame + strict square corners).
/// Avalonia 11.2.5 Win32 WindowImpl::ExtendClientArea() hardcodes DWMWCP_ROUND (2) on show/resize/state changes,
/// so corner preference must NEVER be cache-skipped and must be re-applied after Avalonia updates chrome.
/// </summary>
public static class WindowsDwmHelper
{
    internal const int DwmwaUseImmersiveDarkMode = 20;
    internal const int DwmwaWindowCornerPreference = 33;
    internal const int DwmwcpDoNotRound = 1;

    private static readonly ConcurrentDictionary<IntPtr, bool> AppliedDarkState = new();

    internal static Func<IntPtr, int, int, int> DwmAttributeWriter = NativeSetAttribute;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static int NativeSetAttribute(IntPtr hwnd, int attr, int value)
    {
        int local = value;
        return DwmSetWindowAttribute(hwnd, attr, ref local, sizeof(int));
    }

    internal static void ResetForTests()
    {
        AppliedDarkState.Clear();
        DwmAttributeWriter = NativeSetAttribute;
    }

    internal static bool HasCachedDarkState(IntPtr hwnd) => AppliedDarkState.ContainsKey(hwnd);

    public static void ApplySquareChromeToHandle(IntPtr hwnd, bool isDark)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (!AppliedDarkState.TryGetValue(hwnd, out bool prevDark) || prevDark != isDark)
            {
                DwmAttributeWriter(hwnd, DwmwaUseImmersiveDarkMode, isDark ? 1 : 0);
                AppliedDarkState[hwnd] = isDark;
            }

            // Always enforce DWMWCP_DONOTROUND unconditionally so Avalonia's ExtendClientArea()
            // cannot revert corners back to DWMWCP_ROUND on Show/WM_SIZE/Minimize/Restore/DPI changes.
            DwmAttributeWriter(hwnd, DwmwaWindowCornerPreference, DwmwcpDoNotRound);
        }
        catch
        {
            // Older Windows builds ignore unsupported DWM attributes gracefully
        }
    }

    public static void ReleaseHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        AppliedDarkState.TryRemove(hwnd, out _);
    }

    public static void ApplyModernChrome(Window window, bool isDark)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var handle = window.TryGetPlatformHandle();
            if (handle == null || handle.Handle == IntPtr.Zero) return;
            ApplySquareChromeToHandle(handle.Handle, isDark);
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
                ReleaseHandle(handle.Handle);
            }
        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// Attaches unified square-corner &amp; dark-frame enforcement across the entire Window lifecycle:
    /// Opened, Loaded, WindowState/IsVisible/ExtendClientArea/DecorationMargin changes, and ThemeApplied.
    /// Captures the Win32 HWND before Closed because Avalonia clears TopLevel.PlatformImpl prior to raising Closed.
    /// </summary>
    public static void AttachSquareChrome(Window window, Func<bool> resolveIsDark)
    {
        IntPtr capturedHwnd = IntPtr.Zero;
        bool isClosed = false;
        bool refreshQueued = false;

        void ApplyNow()
        {
            if (isClosed) return;
            try
            {
                var handle = window.TryGetPlatformHandle();
                if (handle != null && handle.Handle != IntPtr.Zero)
                {
                    capturedHwnd = handle.Handle;
                }
            }
            catch { /* ignore */ }

            if (!OperatingSystem.IsWindows() || capturedHwnd == IntPtr.Zero) return;
            ApplySquareChromeToHandle(capturedHwnd, resolveIsDark());
        }

        void ScheduleRefresh()
        {
            if (isClosed || refreshQueued) return;
            refreshQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                refreshQueued = false;
                ApplyNow();
            }, DispatcherPriority.Render);
        }

        void OnOpened(object? sender, EventArgs e)
        {
            ApplyNow();
            ScheduleRefresh();
        }

        void OnLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ScheduleRefresh();

        void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Window.WindowStateProperty ||
                e.Property == Visual.IsVisibleProperty ||
                e.Property == Window.IsExtendedIntoWindowDecorationsProperty ||
                e.Property == Window.WindowDecorationMarginProperty)
            {
                ScheduleRefresh();
            }
        }

        void OnThemeApplied() => ScheduleRefresh();

        window.Opened += OnOpened;
        window.Loaded += OnLoaded;
        window.PropertyChanged += OnPropertyChanged;
        DesktopThemeManager.ThemeApplied += OnThemeApplied;
        window.Closed += (_, _) =>
        {
            isClosed = true;
            window.Opened -= OnOpened;
            window.Loaded -= OnLoaded;
            window.PropertyChanged -= OnPropertyChanged;
            DesktopThemeManager.ThemeApplied -= OnThemeApplied;
            if (capturedHwnd != IntPtr.Zero)
            {
                ReleaseHandle(capturedHwnd);
            }
            else
            {
                ReleaseWindowState(window);
            }
        };
    }
}
