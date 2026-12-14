using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using VRCX.Agent.Core;
using VRCX.Desktop.Shared;

namespace VRCX.SyncPlugin;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        SyncLogTarget.Start();
        try
        {
            return Run(args);
        }
        finally
        {
            SyncLogTarget.Stop();
        }
    }

    private static int Run(string[] args)
    {
        bool registerAutoStart = false;
        bool unregisterAutoStart = false;
        bool backgroundMode = false;
        bool autoStartLaunch = false;
        bool syncOnce = false;
        int? attachedPid = null;
        string? customDataDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--register-autostart", StringComparison.OrdinalIgnoreCase))
            {
                registerAutoStart = true;
            }
            else if (arg.Equals("--unregister-autostart", StringComparison.OrdinalIgnoreCase))
            {
                unregisterAutoStart = true;
            }
            else if (arg.Equals("--background", StringComparison.OrdinalIgnoreCase))
            {
                backgroundMode = true;
            }
            else if (arg.Equals("--autostart", StringComparison.OrdinalIgnoreCase))
            {
                autoStartLaunch = true;
                backgroundMode = true;
            }
            else if (arg.Equals("--sync-once", StringComparison.OrdinalIgnoreCase))
            {
                syncOnce = true;
            }
            else if (arg.Equals("--attached-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length &&
                     int.TryParse(args[i + 1], out int parsedPid) && parsedPid > 0)
            {
                attachedPid = parsedPid;
                i++;
            }
            else if (arg.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                customDataDir = args[i + 1];
                i++;
            }
        }

        if (registerAutoStart)
        {
            bool ok = DesktopAutoStartManager.SetPluginAutoStart(true, Environment.ProcessPath);
            return ok ? 0 : 1;
        }

        if (unregisterAutoStart)
        {
            DesktopAutoStartManager.SetPluginAutoStart(false);
            SignalRunningPluginEvent(DesktopConfigStore.PluginShutdownEventName);
            return 0;
        }

        var configStore = new DesktopConfigStore(customDataDir);
        if (syncOnce)
        {
            using var coordinator = new SplitSyncCoordinator(configStore, DesktopSyncModes.OnOpen);
            coordinator.RunParallelSyncCycleAsync(CancellationToken.None).GetAwaiter().GetResult();
            return 0;
        }

        // Enforce strict singleton so attached desktop mode and background auto-start mode never double-upload logs.
        using var mutex = new Mutex(initiallyOwned: true, name: DesktopConfigStore.PluginMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Existing plugin instance is already active; ask it to reload config and sync immediately.
            SignalRunningPluginEvent(DesktopConfigStore.PluginConfigReloadEventName);
            return 0;
        }

        // Reset stale shutdown event from a previous run
        if (OperatingSystem.IsWindows() &&
            EventWaitHandle.TryOpenExisting(DesktopConfigStore.PluginShutdownEventName, out EventWaitHandle? staleShutdown))
        {
            using (staleShutdown)
            {
                staleShutdown.Reset();
            }
        }

        string modeLabel = backgroundMode || autoStartLaunch
            ? DesktopSyncModes.BackgroundAutoStart
            : DesktopSyncModes.OnOpen;
        bool showTrayIcon = backgroundMode || !attachedPid.HasValue;

        ApplicationConfiguration.Initialize();
        Application.Run(new PluginTrayContext(configStore, modeLabel, showTrayIcon, attachedPid));
        return 0;
    }

    private static void SignalRunningPluginEvent(string eventName)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out EventWaitHandle? handle))
            {
                using (handle)
                {
                    handle.Set();
                }
            }
        }
        catch
        {
            // Ignore when no running plugin owns the event
        }
    }
}
