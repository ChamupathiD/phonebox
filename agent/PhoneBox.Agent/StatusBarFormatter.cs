using System.Globalization;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>Formatted live telemetry strings pushed to the macOS menu bar and quick-actions/power popover.</summary>
internal readonly record struct StatusBarReading(
    bool ShowStats,
    string NetUp,
    string NetDown,
    string SsdPct,
    string MemPct,
    string CpuPct,
    string PowerVal,
    string PowerLabel,
    bool IsCharging,
    string UptimeText,
    string DetailLine,
    string PowerFooterLine);

/// <summary>
/// Pure cross-platform formatter for the compact menu bar stats strip (Network ↑/↓, SSD %, MEM %, CPU %, Power W),
/// Mac uptime, battery durations, and parsers for macOS power/preference outputs.
/// </summary>
internal static partial class StatusBarFormatter
{
    internal static string FormatRate(double bytesPerSec)
    {
        if (!double.IsFinite(bytesPerSec) || bytesPerSec <= 0) return "0 B/s";
        if (bytesPerSec < 1024) return $"{Math.Round(bytesPerSec).ToString("0", CultureInfo.InvariantCulture)} B/s";
        var kb = bytesPerSec / 1024.0;
        if (kb < 1024) return $"{Math.Round(kb).ToString("0", CultureInfo.InvariantCulture)} KB/s";
        var mb = kb / 1024.0;
        if (mb < 10) return $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB/s";
        if (mb < 1024) return $"{Math.Round(mb).ToString("0", CultureInfo.InvariantCulture)} MB/s";
        var gb = mb / 1024.0;
        return gb < 10
            ? $"{gb.ToString("0.0", CultureInfo.InvariantCulture)} GB/s"
            : $"{Math.Round(gb).ToString("0", CultureInfo.InvariantCulture)} GB/s";
    }

    internal static string FormatPercent(double? pct)
    {
        if (pct is not { } v || !double.IsFinite(v)) return "—";
        var clamped = Math.Clamp(Math.Round(v), 0, 100);
        return $"{clamped.ToString("0", CultureInfo.InvariantCulture)}%";
    }

    /// <summary>Compact menu bar wattage (e.g. "6.1W", "42.5W", "105W").</summary>
    internal static string FormatWatts(double? watts)
    {
        if (watts is not { } v || !double.IsFinite(v)) return "—";
        var abs = Math.Max(0.0, Math.Abs(v));
        return abs >= 100.0
            ? $"{Math.Round(abs).ToString("0", CultureInfo.InvariantCulture)}W"
            : $"{abs.ToString("0.0", CultureInfo.InvariantCulture)}W";
    }

    /// <summary>Signed wattage for battery flow ("+28.4W", "-6.1W", "0.0W").</summary>
    internal static string FormatSignedWatts(double watts)
    {
        if (!double.IsFinite(watts) || Math.Abs(watts) < 0.05) return "0.0W";
        var sign = watts > 0 ? "+" : "-";
        var abs = Math.Abs(watts);
        return abs >= 100.0
            ? $"{sign}{Math.Round(abs).ToString("0", CultureInfo.InvariantCulture)}W"
            : $"{sign}{abs.ToString("0.0", CultureInfo.InvariantCulture)}W";
    }

    /// <summary>Compact Mac uptime string (e.g. "Up 3d 14h 22m", "Up 5h 18m", "Up 42m").</summary>
    internal static string FormatUptime(long uptimeSec)
    {
        if (uptimeSec <= 0) return "Up —";
        if (uptimeSec < 60) return "Up <1m";
        var totalMin = uptimeSec / 60;
        var days = totalMin / (24 * 60);
        var hours = (totalMin / 60) % 24;
        var mins = totalMin % 60;
        if (days > 0) return $"Up {days}d {hours}h {mins}m";
        if (hours > 0) return $"Up {hours}h {mins}m";
        return $"Up {mins}m";
    }

    /// <summary>Battery remaining duration ("5h 35m", "42m", "--" when unknown).</summary>
    internal static string FormatDuration(int? seconds)
    {
        if (seconds is not { } s || s < 60) return "--";
        var totalMin = s / 60;
        var h = totalMin / 60;
        var m = totalMin % 60;
        return h > 0 ? $"{h}h {m}m" : $"{m}m";
    }

    /// <summary>Estimated clock time when battery will finish charging or emptying ("19:45").</summary>
    internal static string FormatEta(int? seconds, DateTimeOffset? now = null)
    {
        if (seconds is not { } s || s < 60) return "--";
        var target = (now ?? DateTimeOffset.Now).AddSeconds(s);
        return target.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Compact memory footprint for process energy rows ("909M", "1.2G", "640K").</summary>
    internal static string FormatBytesCompact(ulong bytes)
    {
        if (bytes < 1024) return $"{bytes}B";
        var kb = bytes / 1024.0;
        if (kb < 1024) return $"{Math.Round(kb).ToString("0", CultureInfo.InvariantCulture)}K";
        var mb = kb / 1024.0;
        if (mb < 1024) return $"{Math.Round(mb).ToString("0", CultureInfo.InvariantCulture)}M";
        var gb = mb / 1024.0;
        return gb < 10
            ? $"{gb.ToString("0.0", CultureInfo.InvariantCulture)}G"
            : $"{Math.Round(gb).ToString("0", CultureInfo.InvariantCulture)}G";
    }

    internal static double? ComputeSsdPercent(IReadOnlyList<DiskInfo>? disks)
    {
        if (disks is null || disks.Count == 0) return null;
        var sys = disks.FirstOrDefault(d => d.IsSystem && d.TotalGb > 0)
            ?? disks.FirstOrDefault(d => d.Name == "/" && d.TotalGb > 0)
            ?? disks.FirstOrDefault(d => d.TotalGb > 0);
        if (sys is null || !(sys.TotalGb > 0)) return null;
        return Math.Clamp(100.0 * sys.UsedGb / sys.TotalGb, 0, 100);
    }

    internal static double? ComputeMemoryPercent(double usedGb, double totalGb)
    {
        if (!double.IsFinite(usedGb) || !double.IsFinite(totalGb) || !(totalGb > 0)) return null;
        return Math.Clamp(100.0 * usedGb / totalGb, 0, 100);
    }

    internal static StatusBarReading Format(PcSnapshot? snap, StatusBarConfig? cfg, MacPowerSnapshot? power = null)
    {
        var bar = cfg ?? new StatusBarConfig();
        var showStats = bar.AnyMetricShown;

        var up = FormatRate(snap?.NetUpBps ?? 0);
        var down = FormatRate(snap?.NetDownBps ?? 0);
        var ssdNum = ComputeSsdPercent(snap?.Disks);
        var memNum = snap is not null ? ComputeMemoryPercent(snap.RamUsedGb, snap.RamTotalGb) : null;
        var cpuNum = snap?.Cpu;

        var ssd = FormatPercent(ssdNum);
        var mem = FormatPercent(memNum);
        var cpu = FormatPercent(cpuNum);

        var pwr = power ?? snap?.Power;
        var isCharging = pwr?.IsCharging == true;
        string powerVal = "";
        string powerLabel = "";
        if (showStats && bar.ShowPower && pwr is not null)
        {
            var headlineW = pwr.IsCharging && pwr.SystemInW > 0 ? pwr.SystemInW : pwr.SystemLoadW;
            powerVal = FormatWatts(headlineW);
            powerLabel = pwr.IsCharging ? "CHG" : pwr.ExternalConnected ? "AC" : "PWR";
        }

        var uptimeText = FormatUptime(snap?.UptimeSec ?? 0);

        var detail = snap is null
            ? "Sampling system metrics…"
            : $"CPU {cpu}  ·  MEM {mem} ({snap.RamUsedGb.ToString("0.0", CultureInfo.InvariantCulture)}/{snap.RamTotalGb.ToString("0.#", CultureInfo.InvariantCulture)} GB)  ·  SSD {ssd}  ·  ↑ {up}  ↓ {down}";

        string powerFooter;
        if (pwr is not null)
        {
            var headlineW = pwr.IsCharging && pwr.SystemInW > 0 ? pwr.SystemInW : pwr.SystemLoadW;
            var stateWord = pwr.IsCharging
                ? $"Charging {FormatWatts(headlineW)}"
                : pwr.ExternalConnected
                    ? (pwr.FullyCharged ? $"Plugged · {FormatWatts(headlineW)}" : $"AC · {FormatWatts(headlineW)}")
                    : $"Battery {FormatWatts(headlineW)}";
            var remain = FormatDuration(pwr.TimeRemainingSec);
            var remainPart = pwr.ExternalConnected && pwr.AdapterRatedW > 0
                ? $"{pwr.AdapterRatedW}W PD"
                : (remain != "--" ? $"{remain} left" : "");
            var healthPart = pwr.HealthPercent is { } hp ? $"Health {hp.ToString("0.0", CultureInfo.InvariantCulture)}%" : "";
            var parts = new[] { stateWord, $"{pwr.BatteryPercent}%", remainPart, healthPart }
                .Where(s => !string.IsNullOrEmpty(s));
            powerFooter = string.Join("  ·  ", parts);
        }
        else
        {
            powerFooter = "Power telemetry unavailable on this Mac";
        }

        return new StatusBarReading(
            ShowStats: showStats,
            NetUp: showStats && bar.ShowNetwork ? up : "",
            NetDown: showStats && bar.ShowNetwork ? down : "",
            SsdPct: showStats && bar.ShowDisk ? ssd : "",
            MemPct: showStats && bar.ShowMemory ? mem : "",
            CpuPct: showStats && bar.ShowCpu ? cpu : "",
            PowerVal: powerVal,
            PowerLabel: powerLabel,
            IsCharging: isCharging,
            UptimeText: uptimeText,
            DetailLine: detail,
            PowerFooterLine: powerFooter);
    }

    /// <summary>Parses <c>pmset -g</c> output for <c>SleepDisabled 1</c> (Don't sleep when closed).</summary>
    internal static bool ParseSleepDisabled(string? pmsetOutput)
    {
        if (string.IsNullOrEmpty(pmsetOutput)) return false;
        return SleepDisabledRe().IsMatch(pmsetOutput);
    }

    [GeneratedRegex(@"(?mi)^\s*SleepDisabled\s+1\b")]
    private static partial Regex SleepDisabledRe();
}
