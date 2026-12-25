using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

internal enum MacQuickAction
{
    Monitor = 0,
    PowerSavingMode = 1,
    NoSleepWhenClosed = 2,
    DarkMode = 3,
    LockScreen = 4,
    KeepScreenOn = 5,
    ScreenSaver = 6,
    CleanScreen = 7,
    CleanKeyboard = 8,
    HideDesktopFiles = 9,
    HideDock = 10,
    HideNotch = 11,
    AutoHideMenuBar = 12,
    EmptyTrash = 13,
    LockDock = 14,
}

/// <summary>
/// Native bridge and controller for the macOS menu bar live stats strip and 5×3 quick-actions popover
/// (<c>libPhoneBoxStatusBar.dylib</c>). Reads states lazily ONLY when the popover opens — zero background polling.
/// </summary>
internal static class MacQuickActions
{
    private const string Native = "PhoneBoxStatusBar";

    internal delegate void ActionCallback(int actionId);
    internal delegate void PopoverOpenCallback();
    internal delegate void SimpleCallback();

    [DllImport(Native)] internal static extern IntPtr phonebox_statusbar_create(IntPtr nsStatusItem, IntPtr nsContextMenu,
        ActionCallback onAction, PopoverOpenCallback onPopoverOpen, SimpleCallback onOpenSettings, SimpleCallback onEnergyScan);
    [DllImport(Native)] internal static extern void phonebox_statusbar_update_stats(IntPtr handle, int showStats, int phoneConnected,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string netUp,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string netDown,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string ssdPct,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string memPct,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string cpuPct,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string powerVal,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string powerLabel,
        int isCharging,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string uptimeText,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string phoneStatus,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detailLine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string powerFooter);
    [DllImport(Native)] internal static extern void phonebox_statusbar_update_power_json(IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string jsonUtf8);
    [DllImport(Native)] internal static extern void phonebox_statusbar_update_energy_apps_async(IntPtr handle, int scanning,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? jsonUtf8);
    [DllImport(Native)] internal static extern int phonebox_statusbar_is_power_tab_active(IntPtr handle);
    [DllImport(Native)] internal static extern void phonebox_statusbar_update_states(IntPtr handle, uint activeMask);
    [DllImport(Native)] internal static extern void phonebox_statusbar_update_states_async(IntPtr handle, uint activeMask);
    [DllImport(Native)] internal static extern int phonebox_statusbar_is_popover_open(IntPtr handle);
    [DllImport(Native)] internal static extern void phonebox_statusbar_close_popover(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_toggle_keep_screen_on(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_get_keep_screen_on(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_toggle_hide_notch(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_get_hide_notch(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_toggle_clean_screen(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_get_clean_screen(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_toggle_clean_keyboard(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_get_clean_keyboard(IntPtr handle);
    [DllImport(Native)] internal static extern int phonebox_statusbar_is_low_power_mode();
    [DllImport(Native)] internal static extern int phonebox_statusbar_is_dark_mode();
    [DllImport(Native)] internal static extern int phonebox_statusbar_read_bool_pref(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string domain,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        int defaultVal);
    [DllImport(Native)] internal static extern int phonebox_statusbar_lock_screen();
    [DllImport(Native)] internal static extern int phonebox_statusbar_confirm_empty_trash();
    [DllImport(Native)] internal static extern void phonebox_statusbar_destroy(IntPtr handle);

    private static volatile bool _lastNoSleepClosed;

    /// <summary>
    /// Reads all instant native states (CoreFoundation preferences, NSProcessInfo, IOKit assertion, overlay flags)
    /// with zero subprocesses in under 1 ms.
    /// </summary>
    internal static uint ReadInstantMask(IntPtr handle, bool includeCachedSleepDisabled = true)
    {
        uint mask = 0;
        if (phonebox_statusbar_is_low_power_mode() != 0) mask |= 1u << (int)MacQuickAction.PowerSavingMode;
        if (includeCachedSleepDisabled && _lastNoSleepClosed) mask |= 1u << (int)MacQuickAction.NoSleepWhenClosed;
        if (phonebox_statusbar_is_dark_mode() != 0) mask |= 1u << (int)MacQuickAction.DarkMode;
        if (handle != IntPtr.Zero)
        {
            if (phonebox_statusbar_get_keep_screen_on(handle) != 0) mask |= 1u << (int)MacQuickAction.KeepScreenOn;
            if (phonebox_statusbar_get_clean_screen(handle) != 0) mask |= 1u << (int)MacQuickAction.CleanScreen;
            if (phonebox_statusbar_get_clean_keyboard(handle) != 0) mask |= 1u << (int)MacQuickAction.CleanKeyboard;
            if (phonebox_statusbar_get_hide_notch(handle) != 0) mask |= 1u << (int)MacQuickAction.HideNotch;
        }
        // Finder defaults CreateDesktop to true (1); 0 means desktop icons are hidden.
        if (phonebox_statusbar_read_bool_pref("com.apple.finder", "CreateDesktop", 1) == 0)
            mask |= 1u << (int)MacQuickAction.HideDesktopFiles;
        if (phonebox_statusbar_read_bool_pref("com.apple.dock", "autohide", 0) != 0)
            mask |= 1u << (int)MacQuickAction.HideDock;
        if (phonebox_statusbar_read_bool_pref("", "_HIHideMenuBar", 0) != 0)
            mask |= 1u << (int)MacQuickAction.AutoHideMenuBar;
        if (phonebox_statusbar_read_bool_pref("com.apple.dock", "contents-immutable", 0) != 0)
            mask |= 1u << (int)MacQuickAction.LockDock;
        return mask;
    }

    /// <summary>Called when the popover opens: updates instant states synchronously and refreshes SleepDisabled off-thread.</summary>
    internal static void RefreshStatesOnPopoverOpen(IntPtr handle, ILogger? log)
    {
        if (handle == IntPtr.Zero) return;
        phonebox_statusbar_update_states(handle, ReadInstantMask(handle));
        _ = Task.Run(() =>
        {
            try
            {
                _lastNoSleepClosed = ReadSleepDisabled();
                phonebox_statusbar_update_states_async(handle, ReadInstantMask(handle));
            }
            catch (Exception ex) { log?.LogDebug(ex, "status bar: pmset state read failed"); }
        });
    }

    /// <summary>Executes one of the 15 quick actions. Native UI/AppKit actions run on the main thread; shell actions run off-thread.</summary>
    internal static void Invoke(int actionId, IntPtr handle, ConfigStore? config, ILogger? log)
    {
        var action = (MacQuickAction)actionId;
        switch (action)
        {
            case MacQuickAction.KeepScreenOn:
                phonebox_statusbar_toggle_keep_screen_on(handle);
                phonebox_statusbar_update_states(handle, ReadInstantMask(handle));
                return;

            case MacQuickAction.HideNotch:
                phonebox_statusbar_toggle_hide_notch(handle);
                phonebox_statusbar_update_states(handle, ReadInstantMask(handle));
                return;

            case MacQuickAction.CleanScreen:
                phonebox_statusbar_toggle_clean_screen(handle);
                phonebox_statusbar_update_states(handle, ReadInstantMask(handle));
                return;

            case MacQuickAction.CleanKeyboard:
                phonebox_statusbar_toggle_clean_keyboard(handle);
                phonebox_statusbar_update_states(handle, ReadInstantMask(handle));
                return;

            case MacQuickAction.LockScreen:
                if (phonebox_statusbar_lock_screen() == 0)
                    _ = Task.Run(() => Run("/usr/bin/pmset", ["displaysleepnow"], 5000, log));
                if (config is not null) Shortcuts.OnLocked?.Invoke(config.Get());
                return;

            case MacQuickAction.EmptyTrash:
                if (phonebox_statusbar_confirm_empty_trash() == 1)
                    _ = Task.Run(() => Run("/usr/bin/osascript", ["-e", "tell application \"Finder\" to empty trash"], 15_000, log));
                return;
        }

        // Non-UI actions run on a worker thread so the popover never stalls.
        _ = Task.Run(() =>
        {
            try
            {
                switch (action)
                {
                    case MacQuickAction.Monitor:
                        Run("/usr/bin/pmset", ["displaysleepnow"], 5000, log);
                        break;

                    case MacQuickAction.PowerSavingMode:
                    {
                        var next = phonebox_statusbar_is_low_power_mode() != 0 ? 0 : 1;
                        RunAdminShell($"/usr/bin/pmset -a lowpowermode {next}", log);
                        Thread.Sleep(150);
                        phonebox_statusbar_update_states_async(handle, ReadInstantMask(handle));
                        break;
                    }

                    case MacQuickAction.NoSleepWhenClosed:
                    {
                        var cur = ReadSleepDisabled();
                        var next = cur ? 0 : 1;
                        if (RunAdminShell($"/usr/bin/pmset -a disablesleep {next}", log))
                        {
                            Thread.Sleep(150);
                            _lastNoSleepClosed = ReadSleepDisabled();
                        }
                        phonebox_statusbar_update_states_async(handle, ReadInstantMask(handle));
                        break;
                    }

                    case MacQuickAction.DarkMode:
                        Run("/usr/bin/osascript", ["-e", "tell application \"System Events\" to tell appearance preferences to set dark mode to not dark mode"], 5000, log);
                        Thread.Sleep(150);
                        phonebox_statusbar_update_states_async(handle, ReadInstantMask(handle));
                        break;

                    case MacQuickAction.ScreenSaver:
                        Run("/usr/bin/open", ["-a", "ScreenSaverEngine"], 5000, log);
                        break;

                    case MacQuickAction.HideDesktopFiles:
                    {
                        var currentlyHidden = phonebox_statusbar_read_bool_pref("com.apple.finder", "CreateDesktop", 1) == 0;
                        var createDesktop = currentlyHidden ? "true" : "false";
                        Run("/usr/bin/defaults", ["write", "com.apple.finder", "CreateDesktop", "-bool", createDesktop], 5000, log);
                        Run("/usr/bin/killall", ["Finder"], 5000, log);
                        Thread.Sleep(250);
                        phonebox_statusbar_update_states_async(handle, ReadInstantMask(handle));
                        break;
                    }

                    case MacQuickAction.HideDock:
                    {
                        var currentlyHidden = phonebox_statusbar_read_bool_pref("com.apple.dock", "autohide", 0) != 0;
                        var next = currentlyHidden ? "false" : "true";
                        Run("/usr/bin/osascript", ["-e", $"tell application \"System Events\" to tell dock preferences to set autohide to {next}"], 5000, log);
                        Thread.Sleep(150);
                        phonebox_statusbar_update_states_async(handle, ReadInstantMask(handle));
                        break;
                    }

                    case MacQuickAction.AutoHideMenuBar:
                    {
                        var currentlyHidden = phonebox_statusbar_read_bool_pref("", "_HIHideMenuBar", 0) != 0;
                        var next = currentlyHidden ? "false" : "true";
                        Run("/usr/bin/osascript", ["-e", $"tell application \"System Events\" to tell dock preferences to set autohide menu bar to {next}"], 5000, log);
                        Thread.Sleep(150);
                        phonebox_statusbar_update_states_async(handle, ReadInstantMask(handle));
                        break;
                    }

                    case MacQuickAction.LockDock:
                    {
                        var currentlyLocked = phonebox_statusbar_read_bool_pref("com.apple.dock", "contents-immutable", 0) != 0;
                        var next = currentlyLocked ? "false" : "true";
                        Run("/usr/bin/defaults", ["write", "com.apple.dock", "contents-immutable", "-bool", next], 5000, log);
                        Run("/usr/bin/killall", ["Dock"], 5000, log);
                        Thread.Sleep(300);
                        phonebox_statusbar_update_states_async(handle, ReadInstantMask(handle));
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning(ex, "status bar: action {Action} failed", action);
            }
        });
    }

    private static bool ReadSleepDisabled()
    {
        var output = RunCapture("/usr/bin/pmset", ["-g"], 3000);
        return StatusBarFormatter.ParseSleepDisabled(output);
    }

    private static bool RunAdminShell(string cmd, ILogger? log)
    {
        var escaped = cmd.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return Run("/usr/bin/osascript", ["-e", $"do shell script \"{escaped}\" with administrator privileges"], 60_000, log);
    }

    private static bool Run(string file, string[] args, int timeoutMs, ILogger? log)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = AppPaths.NeutralCwd,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return false; }
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            log?.LogDebug(ex, "status bar: command {File} failed", file);
            return false;
        }
    }

    private static string? RunCapture(string file, string[] args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = AppPaths.NeutralCwd,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var text = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 ? text : null;
        }
        catch { return null; }
    }
}
