using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>
/// Raw values read from macOS IOKit <c>AppleSmartBattery</c> (supports both macOS 26/27 nested
/// <c>BatteryData</c> and pre-26 top-level keys). Kept platform-independent for unit testing.
/// </summary>
internal readonly record struct MacBatteryIoRaw(
    bool Present,
    int CurrentCapacityPct,
    int MaxCapacityPct,
    int TopRawCurrentMah,
    int TopRawMaxMah,
    int TopDesignMah,
    int NestedRemainingMah,
    int NestedFullChargeMah,
    int NestedDesignMah,
    int NestedNominalMah,
    int CycleCount,
    int DesignCycleCount,
    int VoltageMv,
    long InstantAmperageMa,
    long AmperageMa,
    bool IsCharging,
    bool FullyCharged,
    bool ExternalConnected,
    int TimeRemainingMin,
    int AvgTimeToEmptyMin,
    int AvgTimeToFullMin,
    int TemperatureCentiC,
    bool HasPowerTelemetry,
    long TelemetrySystemLoadMw,
    long TelemetrySystemPowerInMw,
    long TelemetryBatteryPowerMw,
    long TelemetryEfficiencyLossMw,
    string? AdapterName,
    string? AdapterDescription,
    int AdapterRatedW,
    int AdapterVoltageMv,
    int AdapterCurrentMa,
    int AdapterPowerTier,
    bool AdapterIsWireless);

/// <summary>Raw sensor values read from AppleSMC power &amp; battery keys.</summary>
internal readonly record struct MacSmcPowerRaw(
    bool Available,
    double? SystemTotalW,       // PSTR
    double? DeliveryRateW,      // PDTR
    double? BatteryRateW,       // PPBR
    double? HeatpipeW,          // PHPC
    double? SocRailW,           // PHPS (Apple Silicon M4 Air fallback when PHPC is ~0)
    double? ScreenPowerW,       // first valid of PDBR / PBLR / PBwo
    double? BatteryTempC,       // TB0T
    double? TimeToEmptyMin,     // B0TE
    double? TimeToFullMin,      // B0TF
    double? ChargingFlag);      // CHCC

/// <summary>Normalized live Mac power, battery health, and USB-C PD adapter reading.</summary>
public sealed record MacPowerSnapshot(
    double SystemLoadW,
    double SystemInW,
    double AdapterDrawW,
    double BatteryPowerW,
    double EfficiencyLossW,
    double ScreenPowerW,
    bool ScreenPowerAvailable,
    double SocPowerW,
    bool SocPowerAvailable,
    bool IsCharging,
    bool FullyCharged,
    bool ExternalConnected,
    int BatteryPercent,
    int CurrentMah,
    int FullChargeMah,
    int DesignMah,
    double? HealthPercent,
    int CycleCount,
    int DesignCycleCount,
    double? BatteryTempC,
    double VoltageV,
    double AmperageA,
    int? TimeRemainingSec,
    string? AdapterName,
    string? AdapterDescription,
    int AdapterRatedW,
    double AdapterVoltageV,
    double AdapterAmperageA,
    int AdapterPowerTier,
    bool AdapterIsWireless,
    long TimestampUnix);

/// <summary>Compact point stored in the live in-memory power sparkline ring buffer.</summary>
public readonly record struct PowerHistorySample(
    double SystemLoadW,
    double SystemInW,
    double BatteryPowerW,
    bool IsCharging);

/// <summary>One process row returned by on-demand <c>top -l 2 -o power</c> energy sampling.</summary>
public sealed record ProcessEnergyEntry(
    int Pid,
    string Name,
    double CpuPct,
    ulong MemoryBytes,
    double Impact);

/// <summary>One daily battery health snapshot persisted to <c>battery-health.json</c>.</summary>
public sealed record BatteryHealthPoint(
    string Date,
    int FullChargeMah,
    int DesignMah,
    double HealthPct,
    int CycleCount);

/// <summary>
/// Tracks whether a Mac's SMC display backlight power sensor actually works (MacBook Airs list
/// <c>PBLR</c> but report 0–0.01 W even at full brightness; Pro models report >= 0.3 W and stay
/// valid even if the lid later closes and reads 0 W).
/// </summary>
internal sealed class BrightnessSensorTracker
{
    internal const double MinPlausibleW = 0.1;
    internal const double MaxPlausibleW = 25.0;
    private bool _seen;

    public bool Available => _seen;

    public (double Watts, bool Available) Apply(double? rawWatts)
    {
        var w = rawWatts is { } v && double.IsFinite(v) && v >= 0 && v <= MaxPlausibleW ? v : 0.0;
        if (w >= MinPlausibleW) _seen = true;
        return _seen ? (Math.Round(w, 2), true) : (0.0, false);
    }
}

/// <summary>
/// Pure cross-platform normalization logic for macOS power telemetry (fixing macOS 26/27
/// <c>AppleSmartBattery</c> key moves, <c>TimeRemaining = 65535</c> sentinels, and sticky SMC <c>CHCC</c>).
/// </summary>
internal static class MacPowerNormalizer
{
    internal const int SentinelUnknown = -1;
    internal const int SentinelMax16 = 65535;
    internal const int MaxPlausibleMinutes = 24 * 60;
    private const double MinSocSensorW = 0.1;

    /// <summary>
    /// Picks real mAh values: prefers macOS 27+ nested <c>BatteryData</c> and falls back to legacy
    /// top-level <c>AppleRaw*</c> / <c>DesignCapacity</c> keys.
    /// </summary>
    internal static (int FullChargeMah, int RemainingMah, int DesignMah) ResolveCapacities(in MacBatteryIoRaw io)
    {
        var full = io.NestedFullChargeMah > 0 ? io.NestedFullChargeMah : io.TopRawMaxMah;
        var rem = io.NestedRemainingMah > 0 ? io.NestedRemainingMah : io.TopRawCurrentMah;
        var design = io.NestedDesignMah > 0 ? io.NestedDesignMah : io.TopDesignMah;
        return (Math.Max(0, full), Math.Max(0, rem), Math.Max(0, design));
    }

    /// <summary>
    /// Reliable charging detection that never gets stuck on at 100% due to macOS 27 SMC <c>CHCC</c>.
    /// </summary>
    internal static bool ResolveCharging(in MacBatteryIoRaw io, in MacSmcPowerRaw smc)
    {
        if (io.InstantAmperageMa != 0) return io.InstantAmperageMa > 0;
        if (io.AmperageMa != 0) return io.AmperageMa > 0;
        if (io.FullyCharged) return false;
        if (io.IsCharging) return true;
        if (!io.ExternalConnected) return false;
        return smc.ChargingFlag is > 0.001;
    }

    internal static int? ValidMinutes(int minutes) =>
        minutes != SentinelUnknown && minutes != SentinelMax16 && minutes is >= 1 and <= MaxPlausibleMinutes
            ? minutes
            : null;

    /// <summary>
    /// Picks a plausible remaining-time estimate in seconds, rejecting IOKit <c>65535</c> / <c>-1</c>
    /// sentinels and never trusting <c>CHCC</c> to choose between B0TE and B0TF.
    /// </summary>
    internal static int? ResolveTimeRemainingSeconds(in MacBatteryIoRaw io, in MacSmcPowerRaw smc, bool isCharging)
    {
        if (io.FullyCharged && io.ExternalConnected) return null;

        // Primary: IOKit TimeRemaining (refreshed every few seconds on Apple Silicon)
        if (ValidMinutes(io.TimeRemainingMin) is { } primaryMin)
            return primaryMin * 60;

        // Secondary: directional AvgTimeToFull / AvgTimeToEmpty
        var directional = isCharging ? io.AvgTimeToFullMin : io.AvgTimeToEmptyMin;
        if (ValidMinutes(directional) is { } dirMin)
            return dirMin * 60;

        // Fallback: SMC B0TE / B0TF (check whichever is plausible, ignoring sentinels)
        ReadOnlySpan<double?> smcCandidates = isCharging
            ? [smc.TimeToFullMin, smc.TimeToEmptyMin]
            : [smc.TimeToEmptyMin, smc.TimeToFullMin];
        foreach (var candidate in smcCandidates)
        {
            if (candidate is { } m && double.IsFinite(m) && m >= 1 && m <= MaxPlausibleMinutes && (int)Math.Round(m) != SentinelMax16)
                return (int)Math.Round(m * 60.0);
        }
        return null;
    }

    /// <summary>Selects the first believable display backlight power reading from SMC keys.</summary>
    internal static double? PickScreenPower(ReadOnlySpan<double?> candidates)
    {
        foreach (var c in candidates)
        {
            if (c is { } v && double.IsFinite(v) && v > 0 && v <= BrightnessSensorTracker.MaxPlausibleW)
                return v;
        }
        return null;
    }

    internal static MacPowerSnapshot Compose(
        in MacBatteryIoRaw io,
        in MacSmcPowerRaw smc,
        BrightnessSensorTracker? brightnessTracker = null,
        long? unixTimestamp = null)
    {
        var (fullMah, remMah, designMah) = ResolveCapacities(io);
        var isCharging = ResolveCharging(io, smc);
        var timeSec = ResolveTimeRemainingSeconds(io, smc, isCharging);

        // Battery level %: macOS 27 CurrentCapacity/MaxCapacity is already 0..100; older macOS uses raw mAh ratio.
        int pct;
        if (io.MaxCapacityPct > 0)
            pct = Math.Clamp((int)Math.Round(io.CurrentCapacityPct * 100.0 / io.MaxCapacityPct), 0, 100);
        else if (fullMah > 0)
            pct = Math.Clamp((int)Math.Round(remMah * 100.0 / fullMah), 0, 100);
        else
            pct = Math.Clamp(io.CurrentCapacityPct, 0, 100);

        double? healthPct = fullMah > 0 && designMah > 0
            ? Math.Round(Math.Clamp(fullMah * 100.0 / designMah, 0, 100), 1)
            : null;

        // Electrical metrics from IOKit
        var voltageV = io.VoltageMv > 0 ? Math.Round(io.VoltageMv / 1000.0, 2) : 0.0;
        var ampMa = io.InstantAmperageMa != 0 ? io.InstantAmperageMa : io.AmperageMa;
        var amperageA = Math.Round(ampMa / 1000.0, 2);
        var electricalBatteryW = io.VoltageMv > 0 && ampMa != 0
            ? (io.VoltageMv / 1000.0) * (ampMa / 1000.0)
            : 0.0;

        // Efficiency loss in Watts from IOKit PowerTelemetryData (mW -> W)
        var lossW = io.HasPowerTelemetry && io.TelemetryEfficiencyLossMw > 0 && io.ExternalConnected
            ? Math.Round(io.TelemetryEfficiencyLossMw / 1000.0, 2)
            : 0.0;

        // System load, system input, and signed battery power (+ charging, - discharging)
        double systemLoadW;
        double systemInW;
        double batteryPowerW;

        if (smc.Available && smc.SystemTotalW is { } pstr && double.IsFinite(pstr) && pstr >= 0)
        {
            systemLoadW = pstr;
            systemInW = io.ExternalConnected && smc.DeliveryRateW is { } pdtr && double.IsFinite(pdtr) && pdtr > 0
                ? pdtr
                : (io.ExternalConnected && io.HasPowerTelemetry ? Math.Max(0, io.TelemetrySystemPowerInMw / 1000.0) : 0.0);

            if (isCharging)
            {
                var ppbr = smc.BatteryRateW is { } b && double.IsFinite(b) ? Math.Abs(b) : 0.0;
                var delta = Math.Max(0.0, systemInW - systemLoadW);
                batteryPowerW = Math.Max(ppbr, delta);
            }
            else if (io.ExternalConnected && io.FullyCharged && Math.Abs(ampMa) < 20)
            {
                batteryPowerW = 0.0;
            }
            else if (!io.ExternalConnected || ampMa < 0)
            {
                var mag = smc.BatteryRateW is { } b && double.IsFinite(b) && Math.Abs(b) > 0.05
                    ? Math.Abs(b)
                    : (Math.Abs(electricalBatteryW) > 0.05 ? Math.Abs(electricalBatteryW) : systemLoadW);
                batteryPowerW = -mag;
            }
            else
            {
                batteryPowerW = 0.0;
            }
        }
        else if (io.HasPowerTelemetry)
        {
            systemLoadW = Math.Max(0.0, io.TelemetrySystemLoadMw / 1000.0);
            systemInW = io.ExternalConnected ? Math.Max(0.0, io.TelemetrySystemPowerInMw / 1000.0) : 0.0;
            batteryPowerW = io.TelemetryBatteryPowerMw / 1000.0;
            if (!isCharging && !io.ExternalConnected && batteryPowerW > 0) batteryPowerW = -batteryPowerW;
        }
        else
        {
            batteryPowerW = electricalBatteryW;
            systemInW = 0.0;
            systemLoadW = !io.ExternalConnected ? Math.Abs(electricalBatteryW) : 0.0;
        }

        // Adapter draw = delivered system input + adapter conversion loss
        var adapterDrawW = io.ExternalConnected ? Math.Max(0.0, systemInW + lossW) : 0.0;

        // Screen / backlight power (uses sticky tracker so MacBook Air dead PBLR=0.01W stays unavailable)
        var (screenW, screenAvail) = brightnessTracker is not null
            ? brightnessTracker.Apply(smc.ScreenPowerW)
            : (smc.ScreenPowerW is { } sw && sw >= BrightnessSensorTracker.MinPlausibleW && sw <= BrightnessSensorTracker.MaxPlausibleW
                ? (Math.Round(sw, 2), true)
                : (0.0, false));

        // SoC / Heatpipe power: prefer PHPC (Pro/Max heatpipe), fall back to PHPS (Apple Silicon SoC rail on Air)
        double socW = 0.0;
        bool socAvail = false;
        if (smc.HeatpipeW is { } hp && double.IsFinite(hp) && hp >= MinSocSensorW && hp <= 250.0)
        {
            socW = Math.Round(hp, 2);
            socAvail = true;
        }
        else if (smc.SocRailW is { } sr && double.IsFinite(sr) && sr >= MinSocSensorW && sr <= 250.0)
        {
            socW = Math.Round(sr, 2);
            socAvail = true;
        }

        // Battery temperature: SMC TB0T first, fallback to legacy top-level IOKit Temperature (centi-Celsius)
        double? tempC = null;
        if (smc.BatteryTempC is { } t && double.IsFinite(t) && t is > -10 and < 100)
            tempC = Math.Round(t, 1);
        else if (io.TemperatureCentiC is > 0 and < 10000)
            tempC = Math.Round(io.TemperatureCentiC / 100.0, 1);

        var adapterName = !string.IsNullOrWhiteSpace(io.AdapterName)
            ? io.AdapterName
            : (!string.IsNullOrWhiteSpace(io.AdapterDescription) ? io.AdapterDescription : null);

        return new MacPowerSnapshot(
            SystemLoadW: Math.Round(Math.Max(0, systemLoadW), 2),
            SystemInW: Math.Round(Math.Max(0, systemInW), 2),
            AdapterDrawW: Math.Round(Math.Max(0, adapterDrawW), 2),
            BatteryPowerW: Math.Round(batteryPowerW, 2),
            EfficiencyLossW: lossW,
            ScreenPowerW: screenW,
            ScreenPowerAvailable: screenAvail,
            SocPowerW: socW,
            SocPowerAvailable: socAvail,
            IsCharging: isCharging,
            FullyCharged: io.FullyCharged,
            ExternalConnected: io.ExternalConnected,
            BatteryPercent: pct,
            CurrentMah: remMah,
            FullChargeMah: fullMah,
            DesignMah: designMah,
            HealthPercent: healthPct,
            CycleCount: Math.Max(0, io.CycleCount),
            DesignCycleCount: io.DesignCycleCount > 0 ? io.DesignCycleCount : 1000,
            BatteryTempC: tempC,
            VoltageV: voltageV,
            AmperageA: amperageA,
            TimeRemainingSec: timeSec,
            AdapterName: adapterName,
            AdapterDescription: io.AdapterDescription,
            AdapterRatedW: Math.Max(0, io.AdapterRatedW),
            AdapterVoltageV: io.AdapterVoltageMv > 0 ? Math.Round(io.AdapterVoltageMv / 1000.0, 1) : 0.0,
            AdapterAmperageA: io.AdapterCurrentMa > 0 ? Math.Round(io.AdapterCurrentMa / 1000.0, 2) : 0.0,
            AdapterPowerTier: Math.Max(0, io.AdapterPowerTier),
            AdapterIsWireless: io.AdapterIsWireless,
            TimestampUnix: unixTimestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }
}

/// <summary>
/// Pure parser for macOS <c>top -l 2 -o power -stats pid,command,cpu,mem,power</c> output
/// (Activity Monitor's per-app energy impact without root or a privileged helper).
/// </summary>
internal static class ProcessEnergyParser
{
    internal static IReadOnlyList<ProcessEnergyEntry> ParseTopOutput(string? text, int maxCount = 8)
    {
        if (string.IsNullOrEmpty(text) || maxCount <= 0) return [];
        var headerAt = text.LastIndexOf("PID", StringComparison.Ordinal);
        if (headerAt < 0) return [];

        var rows = new List<ProcessEnergyEntry>();
        using var reader = new StringReader(text[headerAt..]);
        _ = reader.ReadLine(); // skip header line
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) continue;

            var n = parts.Length;
            if (!double.TryParse(parts[n - 3], NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu)) continue;
            if (ParseMem(parts[n - 2]) is not { } mem) continue;
            if (!double.TryParse(parts[n - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var impact)) continue;

            var name = string.Join(' ', parts, 1, n - 4);
            if (string.Equals(name, "top", StringComparison.OrdinalIgnoreCase)) continue;
            if (!double.IsFinite(impact) || impact <= 0.0) continue;

            rows.Add(new ProcessEnergyEntry(pid, name, Math.Round(cpu, 1), mem, Math.Round(impact, 1)));
            if (rows.Count >= maxCount) break;
        }
        return rows;
    }

    internal static ulong? ParseMem(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var s = token.Trim().TrimEnd('+', '-');
        if (s.Length == 0) return null;
        var suffix = char.ToUpperInvariant(s[^1]);
        ulong mul;
        string numPart;
        switch (suffix)
        {
            case 'B': mul = 1UL; numPart = s[..^1]; break;
            case 'K': mul = 1UL << 10; numPart = s[..^1]; break;
            case 'M': mul = 1UL << 20; numPart = s[..^1]; break;
            case 'G': mul = 1UL << 30; numPart = s[..^1]; break;
            case 'T': mul = 1UL << 40; numPart = s[..^1]; break;
            default: mul = 1UL; numPart = s; break;
        }
        if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) || !double.IsFinite(num) || num < 0)
            return null;
        return (ulong)Math.Round(num * mul);
    }
}

/// <summary>
/// Persists one daily battery capacity / health snapshot in <c>battery-health.json</c> so decay is
/// tracked across months and survives app upgrades with near-zero disk I/O (at most 1 write/day).
/// </summary>
internal sealed class BatteryHealthStore
{
    private const int MaxDays = 3650;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly Lock _lock = new();
    private List<BatteryHealthPoint> _points;
    private string? _lastRecordedDate;

    public BatteryHealthStore(string filePath)
    {
        _path = filePath;
        _points = Load(filePath);
        _lastRecordedDate = _points.Count > 0 ? _points[^1].Date : null;
    }

    public IReadOnlyList<BatteryHealthPoint> Points
    {
        get { lock (_lock) return [.. _points]; }
    }

    /// <summary>Records today's snapshot once per calendar day (updates today's entry only on first valid reading).</summary>
    public bool RecordIfDue(int fullChargeMah, int designMah, int cycleCount, DateOnly? today = null)
    {
        if (fullChargeMah <= 0 || designMah <= 0) return false;
        var dateStr = (today ?? DateOnly.FromDateTime(DateTime.Now)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (_lock)
        {
            if (_lastRecordedDate == dateStr) return false;
            var pct = Math.Round(Math.Clamp(fullChargeMah * 100.0 / designMah, 0, 100), 1);
            var point = new BatteryHealthPoint(dateStr, fullChargeMah, designMah, pct, Math.Max(0, cycleCount));
            var idx = _points.FindIndex(p => p.Date == dateStr);
            if (idx >= 0) _points[idx] = point;
            else _points.Add(point);
            _points.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date));
            if (_points.Count > MaxDays) _points.RemoveRange(0, _points.Count - MaxDays);
            _lastRecordedDate = dateStr;
            SaveUnlocked();
            return true;
        }
    }

    /// <summary>Returns a concise summary of the recorded battery health trend (e.g. "30d: -0.4%" or "1d tracked").</summary>
    public string TrendSummary()
    {
        lock (_lock)
        {
            if (_points.Count == 0) return "No history yet";
            if (_points.Count == 1) return "1d tracked";
            var first = _points[0];
            var last = _points[^1];
            var delta = Math.Round(last.HealthPct - first.HealthPct, 1);
            var sign = delta > 0 ? "+" : "";
            return $"{_points.Count}d: {sign}{delta.ToString("0.0", CultureInfo.InvariantCulture)}%";
        }
    }

    private static List<BatteryHealthPoint> Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var list = JsonSerializer.Deserialize<List<BatteryHealthPoint>>(File.ReadAllText(path), JsonOpts);
            return list?.Where(p => !string.IsNullOrWhiteSpace(p.Date) && p.FullChargeMah > 0 && p.DesignMah > 0).ToList() ?? [];
        }
        catch { return []; }
    }

    private void SaveUnlocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_points, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { /* best-effort persistence; never interrupt power sampling */ }
    }
}
