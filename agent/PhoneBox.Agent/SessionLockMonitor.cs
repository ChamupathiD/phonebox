using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

/// <summary>
/// Cross-platform host session lock/display-sleep state exposed in <c>/api/state</c> as <c>sessionLocked</c> so both
/// Wi-Fi and USB panels can react (e.g. AMOLED pure-black blackout when the Mac/PC locks or its display sleeps).
/// </summary>
internal static class HostSessionState
{
    private static volatile bool _macLocked;
    private static volatile bool _linuxLocked;

    public static bool MacLocked { get => _macLocked; set => _macLocked = value; }
    public static bool LinuxLocked { get => _linuxLocked; set => _linuxLocked = value; }

    public static bool IsLocked(AgentConfig? cfg)
    {
        if (OperatingSystem.IsMacOS())
            return (cfg?.Display.FollowComputerLock == true || cfg?.Display.BlackoutWhenLocked == true) && _macLocked;
        if (OperatingSystem.IsWindows())
            return WindowsSessionState.Locked || (cfg?.Display.BlackoutWhenLocked == true && WindowsSessionState.SessionLocked);
        if (OperatingSystem.IsLinux())
            return cfg?.Display.BlackoutWhenLocked == true && _linuxLocked;
        return false;
    }

    internal static bool Evaluate(bool isMac, bool isWindows, bool isLinux, AgentConfig? cfg,
        bool macLocked, bool windowsHeldDark, bool windowsSessionLocked, bool linuxLocked)
    {
        if (isMac) return (cfg?.Display.FollowComputerLock == true || cfg?.Display.BlackoutWhenLocked == true) && macLocked;
        if (isWindows) return windowsHeldDark || (cfg?.Display.BlackoutWhenLocked == true && windowsSessionLocked);
        if (isLinux) return cfg?.Display.BlackoutWhenLocked == true && linuxLocked;
        return false;
    }
}

/// <summary>
/// Follows the host computer's lock and display-sleep state across macOS, Windows, and Linux.
/// On macOS, syncs USB screens when <c>FollowComputerLock</c> is enabled and also publishes live lock/display-sleep
/// state over Wi-Fi and USB when <c>BlackoutWhenLocked</c> or <c>FollowComputerLock</c> is enabled.
/// On Windows, runs <see cref="WindowsSessionPolicy"/>; on Linux, samples <c>loginctl</c> when <c>BlackoutWhenLocked</c> is enabled.
/// </summary>
public sealed class SessionLockMonitor(ConfigStore cfg, AdbReverse adb, ILogger<SessionLockMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var windows = StartWindowsFollower();
        var warned = false;
        var lastLinuxCheck = 0L;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var current = cfg.Get();
                if (OperatingSystem.IsMacOS())
                {
                    var wantLockState = current.Display.FollowComputerLock || current.Display.BlackoutWhenLocked;
                    if (wantLockState)
                    {
                        var locked = MacSessionLock.IsLockedOrAsleep();
                        if (locked is { } state)
                        {
                            if (HostSessionState.MacLocked != state)
                            {
                                HostSessionState.MacLocked = state;
                                StateSignal.Poke();
                            }
                            warned = false;
                        }
                        else if (!warned)
                        {
                            log.LogWarning("Lock sync is unavailable; start the agent in the macOS GUI session");
                            warned = true;
                        }
                    }
                    else if (HostSessionState.MacLocked)
                    {
                        HostSessionState.MacLocked = false;
                        StateSignal.Poke();
                    }

                    if (current.Display.FollowComputerLock)
                    {
                        var available = await adb.SyncSessionAsync(ct);
                        if (!available && !warned)
                        {
                            log.LogWarning("Lock sync is unavailable; start the agent in the macOS GUI session");
                            warned = true;
                        }
                    }
                    else
                    {
                        await adb.ResetSessionAsync(ct);
                        if (!wantLockState) warned = false;
                    }
                }
                else if (OperatingSystem.IsLinux())
                {
                    if (current.Display.BlackoutWhenLocked)
                    {
                        var now = Environment.TickCount64;
                        if (now - lastLinuxCheck >= 2_000)
                        {
                            lastLinuxCheck = now;
                            var locked = LinuxSessionLock.IsLocked() == true;
                            if (HostSessionState.LinuxLocked != locked)
                            {
                                HostSessionState.LinuxLocked = locked;
                                StateSignal.Poke();
                            }
                        }
                    }
                    else if (HostSessionState.LinuxLocked)
                    {
                        HostSessionState.LinuxLocked = false;
                        StateSignal.Poke();
                    }
                }
                else
                {
                    await adb.ResetSessionAsync(ct);
                    warned = false;
                }
                await Task.Delay(TimeSpan.FromSeconds(OperatingSystem.IsMacOS() ? 2 : 1), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not follow the session lock");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    /// <summary>The Windows follower, or null off Windows (and in the cross-platform build, which has no Windows events).</summary>
    private WindowsSessionFollower? StartWindowsFollower()
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return null;
        var policy = new WindowsSessionPolicy(() => cfg.Get().WindowsSession.Follow, () => AdbReverse.SessionEnding, adb.ChosenPhoneControl, log);
        return new WindowsSessionFollower(new WindowsSessionEvents(), policy);
#else
        return null;
#endif
    }
}

/// <summary>Reads the caller's window-server session and display sleep state on macOS. An absent lock key means unlocked.</summary>
internal static class MacSessionLock
{
    public static bool? IsLocked()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var session = CGSessionCopyCurrentDictionary();
        if (session == IntPtr.Zero) return null;
        try
        {
            var onConsole = GetBoolean(session, "kCGSSessionOnConsoleKey");
            var locked = GetBoolean(session, "CGSSessionScreenIsLocked");
            return onConsole == false || locked == true;
        }
        finally { CFRelease(session); }
    }

    /// <summary>True when macOS's main display is currently asleep (zero subprocesses; ~1µs CoreGraphics query).</summary>
    public static bool IsDisplayAsleep()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try { return CGDisplayIsAsleep(CGMainDisplayID()) != 0; }
        catch { return false; }
    }

    /// <summary>True when macOS is locked, switched off-console, or its main display is asleep.</summary>
    public static bool? IsLockedOrAsleep()
    {
        var locked = IsLocked();
        if (locked is null) return null;
        if (locked == true) return true;
        return IsDisplayAsleep();
    }

    private static bool? GetBoolean(IntPtr dictionary, string name)
    {
        var key = CFStringCreateWithCString(IntPtr.Zero, name, 0x08000100); // UTF-8
        if (key == IntPtr.Zero) return null;
        try
        {
            var value = CFDictionaryGetValue(dictionary, key);
            return value == IntPtr.Zero || CFGetTypeID(value) != CFBooleanGetTypeID()
                ? null : CFBooleanGetValue(value) != 0;
        }
        finally { CFRelease(key); }
    }

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGSessionCopyCurrentDictionary();
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGMainDisplayID();
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern uint CGDisplayIsAsleep(uint display);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", CharSet = CharSet.Ansi)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern nint CFGetTypeID(IntPtr value);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern nint CFBooleanGetTypeID();
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern byte CFBooleanGetValue(IntPtr value);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr value);
}

/// <summary>Reads systemd-logind session lock state on Linux (<c>loginctl show-session … -p LockedHint --value</c>).</summary>
internal static class LinuxSessionLock
{
    public static bool? IsLocked()
    {
        if (!OperatingSystem.IsLinux()) return null;
        var sessionId = Environment.GetEnvironmentVariable("XDG_SESSION_ID");
        try
        {
            var psi = new ProcessStartInfo("loginctl")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("show-session");
            if (!string.IsNullOrWhiteSpace(sessionId)) psi.ArgumentList.Add(sessionId);
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add("LockedHint");
            psi.ArgumentList.Add("--value");
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(1500)) { try { p.Kill(); } catch { } return null; }
            if (p.ExitCode != 0) return null;
            var trimmed = output.Trim();
            if (trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
            return null;
        }
        catch { return null; }
    }
}
