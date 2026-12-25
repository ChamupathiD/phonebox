using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// macOS: a menu bar icon (phone symbol and a menu: status, settings, updates, restart, log, start at login, quit) while the agent runs as PhoneBox.app. It talks to AppKit
/// through the Objective-C runtime from the agent's own process, so there is still one binary with one code signature
/// (the Accessibility permission belongs to that identity, see sign-macos-agent). AppKit needs the process's main thread:
/// Program runs the web host on a worker thread and gives the main thread to <see cref="Run"/>.
/// It is on only inside PhoneBox.app (or with --menu-bar): the agent started by setup.sh / launchd or over SSH has no
/// menu bar, and AppKit aborts the process without a login session, which is checked first.
/// </summary>
internal static class MacMenuBar
{
    /// <summary>Inside PhoneBox.app, or asked for with --menu-bar; --no-menu-bar and PHONEBOX_NO_MENU_BAR turn it off.</summary>
    internal static bool Wanted(string[] args, bool inBundle, Func<string, string?> env) =>
        OperatingSystem.IsMacOS()
        && !args.Contains("--no-menu-bar")
        && string.IsNullOrEmpty(env("PHONEBOX_NO_MENU_BAR"))
        && (inBundle || args.Contains("--menu-bar"));

    private const string Lib = "/usr/lib/libobjc.A.dylib";
    [DllImport(Lib)] private static extern IntPtr objc_getClass(string name);
    [DllImport(Lib)] private static extern IntPtr sel_registerName(string name);
    [DllImport(Lib)] private static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, nint extraBytes);
    [DllImport(Lib)] private static extern void objc_registerClassPair(IntPtr cls);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool class_addMethod(IntPtr cls, IntPtr sel, IntPtr imp, string types);
    [DllImport(Lib)] private static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(Lib)] private static extern void objc_autoreleasePoolPop(IntPtr pool);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr self, IntPtr sel);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr self, IntPtr sel, IntPtr a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr self, IntPtr sel, double a);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr self, IntPtr sel, IntPtr a, IntPtr b);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr self, IntPtr sel, IntPtr a, IntPtr b, IntPtr c);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern IntPtr SendMainThread(IntPtr self, IntPtr sel, IntPtr a, IntPtr b, sbyte wait, IntPtr modes);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern IntPtr SendEvent(IntPtr self, IntPtr sel, ulong mask, IntPtr date, IntPtr mode, sbyte dequeue);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern int pthread_main_np();
    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices")] private static extern IntPtr CGSessionCopyCurrentDictionary();
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern void CFRelease(IntPtr cf);

    private delegate void Action3(IntPtr self, IntPtr sel, IntPtr sender);
    private delegate nuint Terminate(IntPtr self, IntPtr sel, IntPtr sender);
    private delegate sbyte Reopen(IntPtr self, IntPtr sel, IntPtr sender, sbyte visibleWindows);
    // kept in fields: the Objective-C runtime holds only the raw function pointers
    private static Action3? _clicked;
    private static Terminate? _shouldTerminate;
    private static Reopen? _shouldReopen;
    private static MacQuickActions.ActionCallback? _quickActionCb;
    private static MacQuickActions.PopoverOpenCallback? _popoverOpenCb;
    private static MacQuickActions.SimpleCallback? _openSettingsCb;
    private static MacQuickActions.SimpleCallback? _energyScanCb;
    private static readonly JsonSerializerOptions PowerJsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static volatile bool _quitting;
    private static ILogger? _log;
    private static IntPtr _app, _menu, _handler, _statusBarCtrl;
    private static Action3? _closeMenuOnMain;

    private static IntPtr Cls(string name) => objc_getClass(name);
    private static IntPtr Sel(string name) => sel_registerName(name);
    private static IntPtr Str(string text)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(text);
        try { return Send(Cls("NSString"), Sel("stringWithUTF8String:"), utf8); }
        finally { Marshal.FreeCoTaskMem(utf8); }
    }

    /// <summary>True when this process may use AppKit: on the main thread, in a logged-in GUI session.</summary>
    internal static bool CanRun()
    {
        if (pthread_main_np() == 0) return false;
        var session = CGSessionCopyCurrentDictionary(); // null without a login session (SSH, a daemon): AppKit would abort
        if (session == IntPtr.Zero) return false;
        CFRelease(session);
        return true;
    }

    /// <summary>One line of the menu. Dynamic parts are re-read about once a second while the menu is closed.</summary>
    internal sealed record MenuEntry(string Title, Action? Click = null, Func<string>? DynamicTitle = null, Func<bool>? Visible = null,
        Func<bool>? Checked = null, Func<bool>? Enabled = null, string Key = "")
    {
        public static readonly MenuEntry Separator = new("-");
        public bool IsSeparator => Title == "-";
    }

    private static MenuEntry[] _entries = [];

    /// <summary>
    /// Shows the live menu bar stats strip + 5×3 quick-actions popover (falling back to the classic icon + menu if the
    /// native status bar dylib is unavailable) and runs the main thread's event loop until <paramref name="hostStopped"/>
    /// says the agent is shutting down. Uses adaptive idle/sleep wait times to minimize wakeups and CPU usage.
    /// </summary>
    internal static void Run(MenuEntry[] entries, Func<bool> hostStopped, CancellationToken stopping, Action stop, Action openSettings, ILogger log,
        SystemMonitor? system = null, ConfigStore? config = null, AdbReverse? adb = null)
    {
        _entries = entries;
        _log = log;
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        var app = _app = Send(Cls("NSApplication"), Sel("sharedApplication"));
        Send(app, Sel("setActivationPolicy:"), (IntPtr)1); // accessory: no Dock icon, no menu bar of its own

        _clicked = (_, _, sender) =>
        {
            var index = (int)Send(sender, Sel("tag"));
            if (index < 0 || index >= _entries.Length || _entries[index].Click is not { } click) return;
            _ = Task.Run(() => Guard(click));
        };
        var target = Cls("PhoneBoxMenuTarget");
        if (target == IntPtr.Zero)
        {
            var created = objc_allocateClassPair(Cls("NSObject"), "PhoneBoxMenuTarget", 0);
            class_addMethod(created, Sel("menuClicked:"), Marshal.GetFunctionPointerForDelegate(_clicked), "v@:@");
            _closeMenuOnMain = (_, _, _) =>
            {
                Send(_menu, Sel("cancelTracking")); // a no-op while no menu is open
                if (_statusBarCtrl != IntPtr.Zero) MacQuickActions.phonebox_statusbar_close_popover(_statusBarCtrl);
            };
            class_addMethod(created, Sel("closeMenu:"), Marshal.GetFunctionPointerForDelegate(_closeMenuOnMain), "v@:@");
            objc_registerClassPair(created);
            target = created;
        }
        var handler = _handler = Send(Send(target, Sel("alloc")), Sel("init"));

        _shouldTerminate = (_, _, _) =>
        {
            Guard(stop);
            var limit = DateTime.UtcNow.AddSeconds(10);
            while (!hostStopped() && DateTime.UtcNow < limit) Thread.Sleep(50);
            return AppRestart.Requested ? 0u : 1u;
        };
        // a second double-click on the running app asks it to "reopen"; with no window it opens the settings instead
        _shouldReopen = (_, _, _, _) => { _ = Task.Run(() => Guard(openSettings)); return 0; };
        var delegateClass = Cls("PhoneBoxAppDelegate");
        if (delegateClass == IntPtr.Zero)
        {
            delegateClass = objc_allocateClassPair(Cls("NSObject"), "PhoneBoxAppDelegate", 0);
            class_addMethod(delegateClass, Sel("applicationShouldTerminate:"), Marshal.GetFunctionPointerForDelegate(_shouldTerminate), "Q@:@");
            class_addMethod(delegateClass, Sel("applicationShouldHandleReopen:hasVisibleWindows:"), Marshal.GetFunctionPointerForDelegate(_shouldReopen), "c@:@c");
            objc_registerClassPair(delegateClass);
        }
        Send(app, Sel("setDelegate:"), Send(Send(delegateClass, Sel("alloc")), Sel("init"))); // the app keeps only a weak reference, so it is never released here

        var menu = _menu = Send(Send(Cls("NSMenu"), Sel("alloc")), Sel("init"));
        Send(menu, Sel("setAutoenablesItems:"), IntPtr.Zero); // we set enabled ourselves
        var items = new IntPtr[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.IsSeparator) items[i] = Send(Cls("NSMenuItem"), Sel("separatorItem"));
            else
            {
                items[i] = Send(Send(Cls("NSMenuItem"), Sel("alloc")), Sel("initWithTitle:action:keyEquivalent:"),
                    Str(entry.Title), entry.Click is null ? IntPtr.Zero : Sel("menuClicked:"), Str(entry.Key));
                Send(items[i], Sel("setTag:"), (IntPtr)i);
                if (entry.Click is not null) Send(items[i], Sel("setTarget:"), handler);
            }
            Send(menu, Sel("addItem:"), items[i]);
        }

        // statusItemWithLength: NSVariableStatusItemLength (-1). The item must stay referenced or the icon disappears.
        var bar = Send(Cls("NSStatusBar"), Sel("systemStatusBar"));
        var item = Send(bar, Sel("statusItemWithLength:"), -1.0);
        Send(item, Sel("retain"));
        if (system is not null) system.StatusBarActive = true;
        try
        {
            var shown = new string?[entries.Length];
            var failed = new bool[entries.Length];
            IntPtr ctrl = IntPtr.Zero;

            // Attach the native live stats strip + 5×3 quick-actions popover if libPhoneBoxStatusBar.dylib is present.
            try
            {
                _quickActionCb = actionId => Guard(() => MacQuickActions.Invoke(actionId, _statusBarCtrl, config, log));
                _popoverOpenCb = () => Guard(() =>
                {
                    if (system is not null) system.StatusBarPopoverOpen = true;
                    Refresh(items, shown, failed);
                    MacQuickActions.RefreshStatesOnPopoverOpen(_statusBarCtrl, log);
                    PushStats(_statusBarCtrl, system, config, adb, forcePowerDetail: true);
                });
                _openSettingsCb = () => _ = Task.Run(() => Guard(openSettings));
                _energyScanCb = () => Guard(() => TriggerEnergyScan(_statusBarCtrl, system, log));
                ctrl = _statusBarCtrl = MacQuickActions.phonebox_statusbar_create(item, menu, _quickActionCb, _popoverOpenCb, _openSettingsCb, _energyScanCb);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                log.LogDebug("menu bar: native status bar extension unavailable ({Msg}); using standard menu", ex.Message);
                ctrl = _statusBarCtrl = IntPtr.Zero;
            }

            if (ctrl == IntPtr.Zero)
            {
                var button = Send(item, Sel("button"));
                var image = Send(Cls("NSImage"), Sel("imageWithSystemSymbolName:accessibilityDescription:"), Str("iphone"), Str("PhoneBox"));
                if (image != IntPtr.Zero)
                {
                    Send(image, Sel("setTemplate:"), (IntPtr)1); // follows the menu bar's light/dark tint
                    Send(button, Sel("setImage:"), image);
                }
                else Send(button, Sel("setTitle:"), Str("PhoneBox"));
                Send(item, Sel("setMenu:"), menu);
            }

            Send(app, Sel("finishLaunching"));
            using var wake = stopping.Register(CloseMenu);
            var mode = Str("kCFRunLoopDefaultMode");

            var lastStatsAt = 0L;
            var lastMenuAt = 0L;
            Refresh(items, shown, failed);
            if (ctrl != IntPtr.Zero) PushStats(ctrl, system, config, adb);

            while (!hostStopped() && !_quitting)
            {
                var pool = objc_autoreleasePoolPush();
                try
                {
                    var now = Environment.TickCount64;
                    var asleep = MacSessionLock.IsDisplayAsleep();
                    var popoverOpen = ctrl != IntPtr.Zero && MacQuickActions.phonebox_statusbar_is_popover_open(ctrl) != 0;
                    if (system is not null) system.StatusBarPopoverOpen = popoverOpen;
                    var barCfg = config?.Get().StatusBar;
                    var statsEveryMs = ComputeUiRefreshMs(asleep, popoverOpen, barCfg);

                    if (ctrl != IntPtr.Zero && !asleep && now - lastStatsAt >= statsEveryMs)
                    {
                        lastStatsAt = now;
                        PushStats(ctrl, system, config, adb, forcePowerDetail: popoverOpen && MacQuickActions.phonebox_statusbar_is_power_tab_active(ctrl) != 0);
                    }
                    // Refresh dropdown menu items lazily (every 15 s when awake, or immediately on popover open).
                    if (!asleep && now - lastMenuAt >= 15_000)
                    {
                        lastMenuAt = now;
                        Refresh(items, shown, failed);
                    }

                    // Sleep efficiently until the next UI refresh or immediately upon any macOS event / shutdown wake.
                    var waitSec = asleep ? 10.0 : Math.Clamp(statsEveryMs / 1000.0, 1.0, 15.0);
                    var until = Send(Cls("NSDate"), Sel("dateWithTimeIntervalSinceNow:"), waitSec);
                    var ev = SendEvent(app, Sel("nextEventMatchingMask:untilDate:inMode:dequeue:"), ulong.MaxValue, until, mode, 1);
                    if (ev != IntPtr.Zero) Send(app, Sel("sendEvent:"), ev);
                }
                finally { objc_autoreleasePoolPop(pool); }
            }
        }
        finally
        {
            if (system is not null)
            {
                system.StatusBarPopoverOpen = false;
                system.StatusBarActive = false;
            }
            if (_statusBarCtrl != IntPtr.Zero)
            {
                var c = _statusBarCtrl;
                _statusBarCtrl = IntPtr.Zero;
                try { MacQuickActions.phonebox_statusbar_destroy(c); } catch { }
            }
            // also when something above threw: an icon with no event loop behind it would just sit in the menu bar, dead
            Send(bar, Sel("removeStatusItem:"), item);
        }
    }

    internal static int ComputeUiRefreshMs(bool displayAsleep, bool popoverOpen, StatusBarConfig? barCfg)
    {
        if (displayAsleep) return 10_000;
        if (popoverOpen) return 2_000;
        if (barCfg?.AnyMetricShown == false) return 10_000;
        return Math.Clamp(barCfg?.IntervalSec ?? 4, 1, 15) * 1000;
    }

    private static void PushStats(IntPtr ctrl, SystemMonitor? system, ConfigStore? config, AdbReverse? adb, bool forcePowerDetail = false)
    {
        var barCfg = config?.Get().StatusBar ?? new StatusBarConfig();
        // Use Snapshot() (NOT Read()) so the menu bar never wakes GPU/SMC temperature loops when no phone is connected.
        var snap = system?.Snapshot();
        var macPower = system?.MacPower;
        var power = snap?.Power ?? macPower?.Latest;
        if (forcePowerDetail && power is null && macPower is not null)
            power = macPower.Sample();

        var reading = StatusBarFormatter.Format(snap, barCfg, power);
        var via = adb is not null ? ApprovalStore.LinkVia(adb.Connected) : null;
        var phoneConnected = via is not null;
        var phoneStatus = PhoneTitle(via);
        MacQuickActions.phonebox_statusbar_update_stats(
            ctrl,
            reading.ShowStats ? 1 : 0,
            phoneConnected ? 1 : 0,
            reading.NetUp,
            reading.NetDown,
            reading.SsdPct,
            reading.MemPct,
            reading.CpuPct,
            reading.PowerVal,
            reading.PowerLabel,
            reading.IsCharging ? 1 : 0,
            reading.UptimeText,
            phoneStatus,
            reading.DetailLine,
            reading.PowerFooterLine);

        if (forcePowerDetail && power is not null && macPower is not null)
        {
            var histSamples = macPower.HistorySnapshot()
                .Select(h => Math.Round(h.IsCharging && h.SystemInW > 0 ? h.SystemInW : h.SystemLoadW, 2))
                .ToArray();
            var healthPoints = macPower.HealthHistory;
            var healthTipLines = new List<string>
            {
                $"Full charge: {power.FullChargeMah} mAh",
                $"Design capacity: {power.DesignMah} mAh",
            };
            if (healthPoints.Count > 0)
            {
                healthTipLines.Add("");
                healthTipLines.Add("Daily health trend:");
                foreach (var pt in healthPoints.TakeLast(7))
                    healthTipLines.Add($"{pt.Date}: {pt.HealthPct.ToString("0.0", CultureInfo.InvariantCulture)}% ({pt.FullChargeMah} mAh, {pt.CycleCount} cyc)");
            }

            var payload = new
            {
                power.SystemLoadW,
                power.SystemInW,
                power.AdapterDrawW,
                power.BatteryPowerW,
                power.EfficiencyLossW,
                power.ScreenPowerW,
                power.ScreenPowerAvailable,
                power.SocPowerW,
                power.SocPowerAvailable,
                power.IsCharging,
                power.FullyCharged,
                power.ExternalConnected,
                power.BatteryPercent,
                power.CurrentMah,
                power.FullChargeMah,
                power.DesignMah,
                power.HealthPercent,
                power.CycleCount,
                power.DesignCycleCount,
                power.BatteryTempC,
                power.VoltageV,
                power.AmperageA,
                power.AdapterName,
                power.AdapterDescription,
                power.AdapterRatedW,
                power.AdapterVoltageV,
                power.AdapterAmperageA,
                power.AdapterPowerTier,
                power.AdapterIsWireless,
                remainDuration = StatusBarFormatter.FormatDuration(power.TimeRemainingSec),
                remainEta = StatusBarFormatter.FormatEta(power.TimeRemainingSec),
                healthTrend = macPower.HealthTrendSummary,
                healthTooltip = string.Join('\n', healthTipLines),
                history = histSamples,
            };
            MacQuickActions.phonebox_statusbar_update_power_json(ctrl, JsonSerializer.Serialize(payload, PowerJsonOpts));
        }
    }

    private static void TriggerEnergyScan(IntPtr ctrl, SystemMonitor? system, ILogger? log)
    {
        var macPower = system?.MacPower;
        if (ctrl == IntPtr.Zero || macPower is null) return;
        MacQuickActions.phonebox_statusbar_update_energy_apps_async(ctrl, 1, null);
        _ = Task.Run(async () =>
        {
            try
            {
                var rows = await macPower.SampleTopEnergyAsync();
                var json = JsonSerializer.Serialize(rows, PowerJsonOpts);
                MacQuickActions.phonebox_statusbar_update_energy_apps_async(ctrl, 0, json);
            }
            catch (Exception ex)
            {
                log?.LogDebug(ex, "status bar: energy scan failed");
                MacQuickActions.phonebox_statusbar_update_energy_apps_async(ctrl, 0, "[]");
            }
        });
    }

    /// <summary>Ends menu tracking on the main thread (the menu may be open); any thread may call it. A no-op with no menu open.</summary>
    private static void CloseMenu()
    {
        if (_menu == IntPtr.Zero) return;
        try
        {
            // the modes menu tracking runs in: it is not the default one, and "common modes" are not accepted here
            var modes = Send(Cls("NSMutableArray"), Sel("array"));
            foreach (var mode in new[] { "kCFRunLoopDefaultMode", "NSEventTrackingRunLoopMode", "NSModalPanelRunLoopMode" }) Send(modes, Sel("addObject:"), Str(mode));
            SendMainThread(_handler, Sel("performSelectorOnMainThread:withObject:waitUntilDone:modes:"), Sel("closeMenu:"), IntPtr.Zero, 0, modes);
        }
        catch (Exception ex) { _log?.LogDebug(ex, "menu bar: could not close the menu"); }
    }

    /// <summary>Applies the dynamic title, visibility, check mark and enabled state of every entry; only a changed title is set again.</summary>
    private static void Refresh(IntPtr[] items, string?[] shown, bool[] failed)
    {
        for (var i = 0; i < _entries.Length; i++)
        {
            var entry = _entries[i];
            if (entry.IsSeparator) continue;
            try
            {
                if (entry.DynamicTitle is { } title && title() is var text && text != shown[i])
                {
                    shown[i] = text;
                    Send(items[i], Sel("setTitle:"), Str(text));
                }
                if (entry.Visible is { } visible) Send(items[i], Sel("setHidden:"), visible() ? IntPtr.Zero : (IntPtr)1);
                if (entry.Checked is { } check) Send(items[i], Sel("setState:"), check() ? (IntPtr)1 : IntPtr.Zero);
                if (entry.Enabled is { } enabled) Send(items[i], Sel("setEnabled:"), enabled() ? (IntPtr)1 : IntPtr.Zero);
            }
            catch (Exception ex)
            {
                // once per entry: this runs every second
                if (!failed[i]) _log?.LogWarning(ex, "menu bar: could not update \"{Title}\"", entry.Title);
                failed[i] = true;
            }
        }
    }

    /// <summary>Opens a URL, file or folder with the system's default application.</summary>
    internal static void OpenUrl(string target)
    {
        var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
        start.ArgumentList.Add(target);
        // open hands the target to Launch Services and returns at once; only the handle is kept, and released here
        using var _ = Process.Start(start);
    }

    /// <summary>The status line: a phone over Wi-Fi counts as connected too, as in the settings (#1161).</summary>
    internal static string PhoneTitle(string? via) => via switch
    {
        null => "Waiting for a phone…",
        "USB" => "Phone connected",
        _ => $"Phone connected ({via})",
    };

    /// <summary>The menu: what the agent is doing, and what the user can ask of it.</summary>
    internal static MenuEntry[] Entries(AdbReverse adb, UpdateService updates, IHostApplicationLifetime life, string settingsUrl, string configDir)
    {
        static void Open(string target) => OpenUrl(target);
        var app = UpdateService.BundleDir(AppContext.BaseDirectory);
        return
        [
            new("PhoneBox " + AppPaths.Version),
            new("Waiting for a phone…", DynamicTitle: () => PhoneTitle(ApprovalStore.LinkVia(adb.Connected))),
            MenuEntry.Separator,
            new("Open Settings", () => Open(settingsUrl), Key: ","),
            MenuEntry.Separator,
            new("Install update", () => _ = updates.ApplyAsync(), DynamicTitle: () => "Install update " + updates.Status().Latest,
                Visible: () => updates.Status() is { AgentUpdate: true } or { AppUpdate: true }),
            new("Check for Updates", () => _ = updates.CheckAsync()),
            new("Restart Agent", () => { AppRestart.Requested = true; life.StopApplication(); }),
            MenuEntry.Separator,
            new("Show Log", () => Open(AppPaths.LogPath)),
            new("Open Config Folder", () => Open(configDir)),
            // read again each time it is drawn: setup.sh may have been run, or removed, since the menu was built
            new("Start at Login", app is null ? null : () => { if (!MacLoginItem.OtherLoginItem) MacLoginItem.Set(!MacLoginItem.Enabled); },
                DynamicTitle: () => MacLoginItem.OtherLoginItem ? "Start at Login (set up by setup.sh)" : "Start at Login",
                Checked: () => MacLoginItem.Enabled || MacLoginItem.OtherLoginItem, Enabled: () => app is not null && !MacLoginItem.OtherLoginItem),
            MenuEntry.Separator,
            new("Quit PhoneBox", () => { _quitting = true; life.StopApplication(); }, Key: "q"),
        ];
    }

    private static void Guard(Action action)
    {
        try { action(); } catch (Exception ex) { _log?.LogWarning(ex, "menu bar: an action failed"); }
    }
}

/// <summary>
/// "Start at Login" for PhoneBox.app: a launchd agent that opens the app when the user logs in. setup.sh's own agent
/// (net.oxog.phonebox.agent) is a different thing and takes precedence; running both would start two instances (setup.sh
/// and install.sh remove this one, and the menu greys the item out while the other exists).
/// It opens the app by its bundle identifier, not by the path it had when the item was ticked: that path may be a mounted
/// disk image or an App Translocation folder, and the app may be moved later.
/// </summary>
internal static class MacLoginItem
{
    internal const string Label = "net.oxog.phonebox.app";
    internal static readonly string Plist = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label + ".plist");
    internal static readonly string SetupScriptPlist = Path.Combine(Path.GetDirectoryName(Plist)!, "net.oxog.phonebox.agent.plist");

    internal const string BundleId = "net.oxog.phonebox.agent";

    internal static bool Enabled => File.Exists(Plist);
    internal static bool OtherLoginItem => File.Exists(SetupScriptPlist);

    /// <summary>Takes effect at the next login; the app that is running now is left alone.</summary>
    internal static void Set(bool on)
    {
        if (!on) { File.Delete(Plist); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(Plist)!);
        File.WriteAllText(Plist, PlistText());
    }

    internal static string PlistText() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
          <key>Label</key><string>{Label}</string>
          <key>ProgramArguments</key><array><string>/usr/bin/open</string><string>-b</string><string>{BundleId}</string></array>
          <key>RunAtLoad</key><true/>
        </dict></plist>
        """;
}
