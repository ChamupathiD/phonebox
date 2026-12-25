using PhoneBox.Agent;
using Xunit;

public sealed class MacPowerTests
{
    [Theory]
    [InlineData(null, "—")]
    [InlineData(double.NaN, "—")]
    [InlineData(0.0, "0.0W")]
    [InlineData(6.14, "6.1W")]
    [InlineData(-6.14, "6.1W")]
    [InlineData(42.56, "42.6W")]
    [InlineData(105.4, "105W")]
    public void FormatWattsProducesCompactTabularLabels(double? watts, string expected)
    {
        Assert.Equal(expected, StatusBarFormatter.FormatWatts(watts));
    }

    [Theory]
    [InlineData(0, "Up —")]
    [InlineData(30, "Up <1m")]
    [InlineData(42 * 60, "Up 42m")]
    [InlineData((5 * 60 + 18) * 60, "Up 5h 18m")]
    [InlineData((3 * 24 * 60 + 14 * 60 + 22) * 60, "Up 3d 14h 22m")]
    public void FormatUptimeMatchesCompactHeaderFormat(long sec, string expected)
    {
        Assert.Equal(expected, StatusBarFormatter.FormatUptime(sec));
    }

    [Theory]
    [InlineData(null, "--")]
    [InlineData(0, "--")]
    [InlineData(45, "--")]
    [InlineData(42 * 60, "42m")]
    [InlineData(335 * 60, "5h 35m")]
    public void FormatDurationHandlesUnknownAndValidDurations(int? sec, string expected)
    {
        Assert.Equal(expected, StatusBarFormatter.FormatDuration(sec));
    }

    [Fact]
    public void ResolveCapacitiesPrefersNestedBatteryDataOnMacOs27AndFallsBackToTopLevel()
    {
        // macOS 27: top-level raw capacities are absent (0), nested BatteryData holds mAh.
        var mac27 = new MacBatteryIoRaw(
            Present: true, CurrentCapacityPct: 68, MaxCapacityPct: 100,
            TopRawCurrentMah: 0, TopRawMaxMah: 0, TopDesignMah: 0,
            NestedRemainingMah: 2743, NestedFullChargeMah: 4258, NestedDesignMah: 4629, NestedNominalMah: 4385,
            CycleCount: 118, DesignCycleCount: 1000, VoltageMv: 11950, InstantAmperageMa: -511, AmperageMa: -511,
            IsCharging: false, FullyCharged: false, ExternalConnected: false,
            TimeRemainingMin: 335, AvgTimeToEmptyMin: 335, AvgTimeToFullMin: 65535, TemperatureCentiC: 0,
            HasPowerTelemetry: true, TelemetrySystemLoadMw: 6106, TelemetrySystemPowerInMw: 0,
            TelemetryBatteryPowerMw: -6106, TelemetryEfficiencyLossMw: 0,
            AdapterName: null, AdapterDescription: null, AdapterRatedW: 0,
            AdapterVoltageMv: 0, AdapterCurrentMa: 0, AdapterPowerTier: 0, AdapterIsWireless: false);

        var (full, rem, design) = MacPowerNormalizer.ResolveCapacities(mac27);
        Assert.Equal(4258, full);
        Assert.Equal(2743, rem);
        Assert.Equal(4629, design);

        // Pre-macOS 26 fallback: nested dict absent, top-level keys used.
        var legacy = mac27 with
        {
            NestedRemainingMah = 0, NestedFullChargeMah = 0, NestedDesignMah = 0,
            TopRawCurrentMah = 4100, TopRawMaxMah = 4300, TopDesignMah = 4500,
        };
        var (lFull, lRem, lDesign) = MacPowerNormalizer.ResolveCapacities(legacy);
        Assert.Equal(4300, lFull);
        Assert.Equal(4100, lRem);
        Assert.Equal(4500, lDesign);
    }

    [Fact]
    public void ChargingDetectionFixesMacOs27StaleSmcChccBugs()
    {
        var smcStuckOn = new MacSmcPowerRaw(Available: true, SystemTotalW: 8.5, DeliveryRateW: 8.5,
            BatteryRateW: 0, HeatpipeW: 0, SocRailW: 2.0, ScreenPowerW: 0, BatteryTempC: 31.0,
            TimeToEmptyMin: 65535, TimeToFullMin: 65535, ChargingFlag: 1.0);

        // 1. Discharging negative amperage overrides stale IOKit IsCharging=true and SMC CHCC=1.0
        var discharging = default(MacBatteryIoRaw) with
        {
            Present = true, InstantAmperageMa = -450, IsCharging = true, ExternalConnected = false,
        };
        Assert.False(MacPowerNormalizer.ResolveCharging(discharging, smcStuckOn));

        // 2. Sitting at 100% on adapter: FullyCharged=true overrides stale SMC CHCC=1.0
        var fullOnAc = default(MacBatteryIoRaw) with
        {
            Present = true, InstantAmperageMa = 0, AmperageMa = 0, FullyCharged = true,
            IsCharging = false, ExternalConnected = true,
        };
        Assert.False(MacPowerNormalizer.ResolveCharging(fullOnAc, smcStuckOn));

        // 3. Actively charging positive amperage reports true
        var charging = default(MacBatteryIoRaw) with
        {
            Present = true, InstantAmperageMa = 1850, ExternalConnected = true, IsCharging = true,
        };
        Assert.True(MacPowerNormalizer.ResolveCharging(charging, smcStuckOn));
    }

    [Fact]
    public void TimeRemainingRejects65535SentinelAndFallsBackToPlausibleSmc()
    {
        var ioSentinel = default(MacBatteryIoRaw) with
        {
            Present = true, TimeRemainingMin = 65535, AvgTimeToEmptyMin = 65535, AvgTimeToFullMin = -1,
        };
        var smcDead = new MacSmcPowerRaw(true, 6, 0, 6, 0, 0, 0, 30, 65535, 65535, 0);
        Assert.Null(MacPowerNormalizer.ResolveTimeRemainingSeconds(ioSentinel, smcDead, isCharging: false));

        var smcValid = smcDead with { TimeToEmptyMin = 210 };
        Assert.Equal(210 * 60, MacPowerNormalizer.ResolveTimeRemainingSeconds(ioSentinel, smcValid, isCharging: false));

        var ioValid = ioSentinel with { TimeRemainingMin = 335 };
        Assert.Equal(335 * 60, MacPowerNormalizer.ResolveTimeRemainingSeconds(ioValid, smcValid, isCharging: false));
    }

    [Fact]
    public void BrightnessSensorTrackerDistinguishesDeadAirSensorFromWorkingProSensor()
    {
        var air = new BrightnessSensorTracker();
        foreach (var v in new[] { 0.0, 0.009, 0.01, 0.0 })
        {
            var (w, avail) = air.Apply(v);
            Assert.False(avail);
            Assert.Equal(0.0, w);
        }

        var pro = new BrightnessSensorTracker();
        var (w1, avail1) = pro.Apply(1.85);
        Assert.True(avail1);
        Assert.Equal(1.85, w1);

        // Lid closed later: stays available with real 0 W reading
        var (w2, avail2) = pro.Apply(0.0);
        Assert.True(avail2);
        Assert.Equal(0.0, w2);
    }

    [Fact]
    public void ComposeMergesAdapterPdDetailsConversionLossAndSocFallback()
    {
        var io = new MacBatteryIoRaw(
            Present: true, CurrentCapacityPct: 55, MaxCapacityPct: 100,
            TopRawCurrentMah: 0, TopRawMaxMah: 0, TopDesignMah: 0,
            NestedRemainingMah: 2340, NestedFullChargeMah: 4258, NestedDesignMah: 4629, NestedNominalMah: 4385,
            CycleCount: 118, DesignCycleCount: 1000, VoltageMv: 12400, InstantAmperageMa: 2100, AmperageMa: 2100,
            IsCharging: true, FullyCharged: false, ExternalConnected: true,
            TimeRemainingMin: 58, AvgTimeToEmptyMin: 65535, AvgTimeToFullMin: 58, TemperatureCentiC: 0,
            HasPowerTelemetry: true, TelemetrySystemLoadMw: 14200, TelemetrySystemPowerInMw: 40500,
            TelemetryBatteryPowerMw: 26300, TelemetryEfficiencyLossMw: 1850,
            AdapterName: "67W USB-C Power Adapter", AdapterDescription: "pd charger",
            AdapterRatedW: 67, AdapterVoltageMv: 20000, AdapterCurrentMa: 3350, AdapterPowerTier: 3, AdapterIsWireless: false);

        var smc = new MacSmcPowerRaw(Available: true, SystemTotalW: 14.2, DeliveryRateW: 40.5,
            BatteryRateW: 26.3, HeatpipeW: 0.01, SocRailW: 4.8, ScreenPowerW: 0.01,
            BatteryTempC: 33.4, TimeToEmptyMin: 65535, TimeToFullMin: 60, ChargingFlag: 1.0);

        var snap = MacPowerNormalizer.Compose(io, smc, new BrightnessSensorTracker(), unixTimestamp: 1700000000);

        Assert.True(snap.IsCharging);
        Assert.True(snap.ExternalConnected);
        Assert.Equal(14.2, snap.SystemLoadW);
        Assert.Equal(40.5, snap.SystemInW);
        Assert.Equal(1.85, snap.EfficiencyLossW);
        Assert.Equal(42.35, snap.AdapterDrawW);
        Assert.Equal(26.3, snap.BatteryPowerW);
        Assert.False(snap.ScreenPowerAvailable);
        Assert.True(snap.SocPowerAvailable);
        Assert.Equal(4.8, snap.SocPowerW);
        Assert.Equal(92.0, snap.HealthPercent);
        Assert.Equal(33.4, snap.BatteryTempC);
        Assert.Equal(67, snap.AdapterRatedW);
        Assert.Equal(20.0, snap.AdapterVoltageV);
        Assert.Equal(3.35, snap.AdapterAmperageA);
        Assert.Equal(3, snap.AdapterPowerTier);
        Assert.Equal(58 * 60, snap.TimeRemainingSec);

        // Status bar formatting uses Charging Power (SystemInW = 40.5W) and CHG label
        var pcSnap = new PcSnapshot(18.0, 45, "Apple M4", 12.0, 16.0, null, 1000, 500, [new DiskInfo("/", 300, 500, true)], 7200, Power: snap);
        var formatted = StatusBarFormatter.Format(pcSnap, new StatusBarConfig());
        Assert.Equal("40.5W", formatted.PowerVal);
        Assert.Equal("CHG", formatted.PowerLabel);
        Assert.True(formatted.IsCharging);
        Assert.Equal("Up 2h 0m", formatted.UptimeText);
        Assert.Contains("67W PD", formatted.PowerFooterLine);
    }

    [Fact]
    public void ProcessEnergyParserExtractsFinalFrameWithSpacesAndMemSuffixes()
    {
        var output = """
            Processes: 500 total
            PID    COMMAND          %CPU MEM    POWER
            1      launchd          0.0  12M    0.0
            2      kernel_task      0.0  1G     0.0

            Processes: 500 total
            PID    COMMAND          %CPU MEM    POWER
            608    WindowServer     35.2 310M+  37.1
            57345  Code Helper (Ren 20.0 1.5G-  21.8
            41538  top              5.2  6160K+ 5.2
            900    idle_app         0.0  64M    0.0
            """;

        var rows = ProcessEnergyParser.ParseTopOutput(output, maxCount: 6);
        Assert.Equal(2, rows.Count);
        Assert.Equal(608, rows[0].Pid);
        Assert.Equal("WindowServer", rows[0].Name);
        Assert.Equal(35.2, rows[0].CpuPct);
        Assert.Equal(310UL << 20, rows[0].MemoryBytes);
        Assert.Equal(37.1, rows[0].Impact);

        Assert.Equal("Code Helper (Ren", rows[1].Name);
        Assert.Equal(3UL << 29, rows[1].MemoryBytes);
        Assert.Equal(21.8, rows[1].Impact);
    }

    [Fact]
    public void BatteryHealthStorePersistsOneSnapshotPerDayAndComputesTrend()
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-health-test-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "battery-health.json");
        try
        {
            var store = new BatteryHealthStore(file);
            Assert.True(store.RecordIfDue(4300, 4629, 110, new DateOnly(2026, 12, 1)));
            // Same calendar day is deduplicated
            Assert.False(store.RecordIfDue(4290, 4629, 111, new DateOnly(2026, 12, 1)));
            Assert.Equal("1d tracked", store.TrendSummary());

            // Next day records and computes trend delta
            Assert.True(store.RecordIfDue(4258, 4629, 118, new DateOnly(2026, 12, 25)));
            Assert.Equal(2, store.Points.Count);
            Assert.Contains("2d:", store.TrendSummary());

            // Survives restart / reload from disk
            var reloaded = new BatteryHealthStore(file);
            Assert.Equal(2, reloaded.Points.Count);
            Assert.Equal(4258, reloaded.Points[^1].FullChargeMah);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

#if !WINDOWS
    [Fact]
    public void MacPowerMonitorReadsLiveHardwareWithoutErrorOnMacOs()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var tmpDir = Path.Combine(Path.GetTempPath(), "phonebox-live-pwr-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var mon = new MacPowerMonitor(tmpDir);
            var snap = mon.Sample();
            Assert.NotNull(snap);
            Assert.True(snap!.SystemLoadW >= 0 && snap.SystemLoadW < 300);
            Assert.InRange(snap.BatteryPercent, 0, 100);
            Assert.True(snap.FullChargeMah > 0 && snap.DesignMah > 0);
            Assert.NotNull(snap.HealthPercent);
            Assert.InRange(snap.HealthPercent!.Value, 10, 100);
            Assert.NotEmpty(mon.HistorySnapshot());
            Assert.NotEmpty(mon.HealthHistory);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
#endif
}
