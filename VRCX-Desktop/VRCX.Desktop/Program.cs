using System;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop;

public static class Program
{
    public const string WebInterFontUri = "avares://Avalonia.Fonts.Inter/Assets#Inter";
    public const string WebNotoSansScFontUri = "avares://VRCX.Desktop/Assets/Fonts#Noto Sans SC";

    public static string? CustomDataDir { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        // Enforce single instance of Desktop UI; second launch brings the existing native window to front.
        using var singleton = new Mutex(initiallyOwned: true, name: DesktopConfigStore.DesktopMutexName, out bool createdNew);
        if (!createdNew)
        {
            if (OperatingSystem.IsWindows() &&
                EventWaitHandle.TryOpenExisting(DesktopConfigStore.DesktopShowWindowEventName, out EventWaitHandle? showEvent))
            {
                using (showEvent)
                {
                    showEvent.Set();
                }
            }
            return 0;
        }

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                CustomDataDir = args[++i];
            }
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder ConfigureWebParityFonts(this AppBuilder builder)
        => builder
            .WithInterFont()
            .With(new FontManagerOptions
            {
                // 1:1 Web src/styles/fonts.css: Inter for Western/numbers + embedded Noto Sans SC (思源黑体) for CJK
                DefaultFamilyName = WebInterFontUri,
                FontFallbacks =
                [
                    new FontFallback { FontFamily = new FontFamily(WebNotoSansScFontUri) }
                ]
            });

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                // Avoid intermittent WinUIComposition swap-chain flicker on frameless Windows windows while keeping GPU acceleration
                CompositionMode = [Win32CompositionMode.RedirectionSurface],
                RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Wgl, Win32RenderingMode.Software]
            })
            .ConfigureWebParityFonts()
            .LogToTrace();
}
