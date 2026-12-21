using System.Globalization;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>Formatted live telemetry strings pushed to the macOS menu bar and quick-actions popover.</summary>
internal readonly record struct StatusBarReading(
    bool ShowStats,
    string NetUp,
    string NetDown,
    string SsdPct,
    string MemPct,
    string CpuPct,
    string DetailLine);

/// <summary>
/// Pure cross-platform formatter for the compact menu bar stats strip (Network ↑/↓, SSD %, MEM %, CPU %)
/// and parsers for macOS power/preference outputs. Kept platform-independent for full unit test coverage.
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

    internal static StatusBarReading Format(PcSnapshot? snap, StatusBarConfig? cfg)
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

        var detail = snap is null
            ? "Sampling system metrics…"
            : $"CPU {cpu}  ·  MEM {mem} ({snap.RamUsedGb.ToString("0.0", CultureInfo.InvariantCulture)}/{snap.RamTotalGb.ToString("0.#", CultureInfo.InvariantCulture)} GB)  ·  SSD {ssd}  ·  ↑ {up}  ↓ {down}";

        return new StatusBarReading(
            ShowStats: showStats,
            NetUp: showStats && bar.ShowNetwork ? up : "",
            NetDown: showStats && bar.ShowNetwork ? down : "",
            SsdPct: showStats && bar.ShowDisk ? ssd : "",
            MemPct: showStats && bar.ShowMemory ? mem : "",
            CpuPct: showStats && bar.ShowCpu ? cpu : "",
            DetailLine: detail);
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
