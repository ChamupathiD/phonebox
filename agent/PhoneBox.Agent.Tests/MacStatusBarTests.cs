using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

public sealed class MacStatusBarTests
{
    [Theory]
    [InlineData(0, "0 B/s")]
    [InlineData(-50, "0 B/s")]
    [InlineData(double.NaN, "0 B/s")]
    [InlineData(double.PositiveInfinity, "0 B/s")]
    [InlineData(512, "512 B/s")]
    [InlineData(19 * 1024, "19 KB/s")]
    [InlineData(201 * 1024, "201 KB/s")]
    [InlineData(1.4 * 1024 * 1024, "1.4 MB/s")]
    [InlineData(42 * 1024 * 1024, "42 MB/s")]
    [InlineData(1.25 * 1024 * 1024 * 1024, "1.3 GB/s")]
    public void FormatRateMatchesCompactMenuBarUnits(double bps, string expected)
    {
        Assert.Equal(expected, StatusBarFormatter.FormatRate(bps));
    }

    [Theory]
    [InlineData(null, "—")]
    [InlineData(double.NaN, "—")]
    [InlineData(0.0, "0%")]
    [InlineData(19.6, "20%")]
    [InlineData(82.1, "82%")]
    [InlineData(115.0, "100%")]
    [InlineData(-4.0, "0%")]
    public void FormatPercentClampsAndRounds(double? pct, string expected)
    {
        Assert.Equal(expected, StatusBarFormatter.FormatPercent(pct));
    }

    [Fact]
    public void FormatSnapshotProducesExpectedStackedColumnsAndRespectsToggles()
    {
        var snap = new PcSnapshot(
            Cpu: 20.4,
            CpuTemp: 46,
            CpuName: "Apple M3",
            RamUsedGb: 13.1,
            RamTotalGb: 16.0,
            Gpu: null,
            NetDownBps: 201 * 1024,
            NetUpBps: 19 * 1024,
            Disks: [new DiskInfo("/", 330, 500, IsSystem: true), new DiskInfo("Backup", 900, 1000, IsSystem: false)],
            UptimeSec: 3600);

        var full = StatusBarFormatter.Format(snap, new StatusBarConfig());
        Assert.True(full.ShowStats);
        Assert.Equal("19 KB/s", full.NetUp);
        Assert.Equal("201 KB/s", full.NetDown);
        Assert.Equal("66%", full.SsdPct);
        Assert.Equal("82%", full.MemPct);
        Assert.Equal("20%", full.CpuPct);
        Assert.Contains("CPU 20%", full.DetailLine);
        Assert.Contains("MEM 82%", full.DetailLine);
        Assert.Contains("SSD 66%", full.DetailLine);

        var cpuOnly = StatusBarFormatter.Format(snap, new StatusBarConfig
        {
            Enabled = true,
            ShowNetwork = false,
            ShowDisk = false,
            ShowMemory = false,
            ShowCpu = true,
            ShowPower = false,
        });
        Assert.True(cpuOnly.ShowStats);
        Assert.Equal("", cpuOnly.NetUp);
        Assert.Equal("", cpuOnly.NetDown);
        Assert.Equal("", cpuOnly.SsdPct);
        Assert.Equal("", cpuOnly.MemPct);
        Assert.Equal("20%", cpuOnly.CpuPct);
        Assert.Equal("", cpuOnly.PowerVal);

        var disabled = StatusBarFormatter.Format(snap, new StatusBarConfig { Enabled = false });
        Assert.False(disabled.ShowStats);
        Assert.Equal("", disabled.NetUp);
        Assert.Equal("", disabled.CpuPct);
    }

    [Fact]
    public void ComputeSsdPercentPrefersSystemVolumeAndHandlesEmptyDisks()
    {
        Assert.Null(StatusBarFormatter.ComputeSsdPercent(null));
        Assert.Null(StatusBarFormatter.ComputeSsdPercent([]));
        var pct = StatusBarFormatter.ComputeSsdPercent([
            new DiskInfo("External", 90, 100, IsSystem: false),
            new DiskInfo("/", 250, 500, IsSystem: true),
        ]);
        Assert.Equal(50.0, pct);
    }

    [Theory]
    [InlineData("System-wide power settings:\n SleepDisabled\t\t1\n displaysleep         10\n", true)]
    [InlineData("System-wide power settings:\n SleepDisabled\t\t0\n displaysleep         10\n", false)]
    [InlineData("System-wide power settings:\n displaysleep         10\n", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ParseSleepDisabledReadsPmsetOutput(string? pmsetOutput, bool expected)
    {
        Assert.Equal(expected, StatusBarFormatter.ParseSleepDisabled(pmsetOutput));
    }

    [Fact]
    public void StatusBarConfigNormalizesAndClampsInterval()
    {
        var low = ConfigStore.Normalize(JsonSerializer.Deserialize<AgentConfig>("""{ "statusBar": { "intervalSec": 0 } }""", ConfigStore.ReadOpts)!);
        Assert.Equal(1, low.StatusBar.IntervalSec);

        var high = ConfigStore.Normalize(JsonSerializer.Deserialize<AgentConfig>("""{ "statusBar": { "intervalSec": 99 } }""", ConfigStore.ReadOpts)!);
        Assert.Equal(15, high.StatusBar.IntervalSec);

        var defaults = ConfigStore.Normalize(new AgentConfig());
        Assert.True(defaults.StatusBar.Enabled);
        Assert.True(defaults.StatusBar.ShowNetwork);
        Assert.True(defaults.StatusBar.ShowDisk);
        Assert.True(defaults.StatusBar.ShowMemory);
        Assert.True(defaults.StatusBar.ShowCpu);
        Assert.True(defaults.StatusBar.ShowPower);
        Assert.Equal(4, defaults.StatusBar.IntervalSec);
        Assert.True(defaults.StatusBar.LowResourceIdle);
    }

    [Fact]
    public void DefaultConfigsIncludeStatusBarSection()
    {
        foreach (var name in new[] { "config.default.json", "config.default.linux.json", "config.default.macos.json" })
        {
            using var stream = typeof(AgentConfig).Assembly.GetManifestResourceStream(name);
            Assert.NotNull(stream);
            using var doc = JsonDocument.Parse(stream, new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var sb = doc.RootElement.GetProperty("statusBar");
            Assert.True(sb.GetProperty("enabled").GetBoolean());
            Assert.True(sb.GetProperty("showPower").GetBoolean());
            Assert.True(sb.GetProperty("lowResourceIdle").GetBoolean());
            Assert.Equal(4, sb.GetProperty("intervalSec").GetInt32());
            Assert.True(doc.RootElement.GetProperty("display").GetProperty("aodWhenDisconnected").GetBoolean());
        }
    }

    [Fact]
    public void AdaptiveSamplingThrottlesWhenIdleAndDisplayAsleep()
    {
        var cfg = new StatusBarConfig { Enabled = true, IntervalSec = 4, LowResourceIdle = true };

        // Under low-resource mode, active phone panel and menu bar share the calm configured IntervalSec (4s)
        Assert.Equal(4000, SystemMonitor.ComputeSampleDelayMs(panelReading: true, statusBarActive: true, displayAsleep: false, cfg));
        Assert.Equal(4000, SystemMonitor.ComputeSampleDelayMs(panelReading: false, statusBarActive: true, displayAsleep: false, cfg));

        // Display asleep + no phone reading drops to 15s
        Assert.Equal(15_000, SystemMonitor.ComputeSampleDelayMs(panelReading: false, statusBarActive: true, displayAsleep: true, cfg));

        // Neither phone nor menu bar active uses calm 10s cadence
        Assert.Equal(10_000, SystemMonitor.ComputeSampleDelayMs(panelReading: false, statusBarActive: false, displayAsleep: false, cfg));

        // Heavy GPU/SMC sensors scale to 2x IntervalSec (min 8s) under low-resource mode
        Assert.Equal(8000, SystemMonitor.ComputeSensorDelayMs(cfg));

        // Opting out of LowResourceIdle restores fast 1s / 2s cadence
        var optOut = new StatusBarConfig { Enabled = true, IntervalSec = 5, LowResourceIdle = false };
        Assert.Equal(1000, SystemMonitor.ComputeSampleDelayMs(panelReading: false, statusBarActive: false, displayAsleep: true, optOut));
        Assert.Equal(2000, SystemMonitor.ComputeSensorDelayMs(optOut));
    }

    [Fact]
    public void GpuAndTempPollingPauseWhenIdleUnlessRuleOrOptOutRequiresThem()
    {
        var withGpuAndTemp = ConfigStore.Normalize(JsonSerializer.Deserialize<AgentConfig>("""
            {
              "statusBar": { "lowResourceIdle": true },
              "pages": [{ "id": "p", "title": "P", "enabled": true, "widgets": [{ "type": "gpu", "x": 0, "y": 0, "w": 6, "h": 3 }] }]
            }
            """, ConfigStore.ReadOpts)!);

        // No phone connected -> pause GPU and SMC temperature reads
        Assert.False(SystemMonitor.ShouldSampleGpuNow(withGpuAndTemp, panelReading: false, displayAsleep: false));
        Assert.False(SystemMonitor.ShouldSampleTempsNow(withGpuAndTemp, panelReading: false, displayAsleep: false));

        // Phone connected + awake -> sample GPU and SMC temperatures
        Assert.True(SystemMonitor.ShouldSampleGpuNow(withGpuAndTemp, panelReading: true, displayAsleep: false));
        Assert.True(SystemMonitor.ShouldSampleTempsNow(withGpuAndTemp, panelReading: true, displayAsleep: false));

        // Display asleep -> pause both
        Assert.False(SystemMonitor.ShouldSampleGpuNow(withGpuAndTemp, panelReading: true, displayAsleep: true));
        Assert.False(SystemMonitor.ShouldSampleTempsNow(withGpuAndTemp, panelReading: true, displayAsleep: true));

        // Enabled cpu-temp-above rule keeps SMC temp sampling active even when idle
        var withTempRule = ConfigStore.Normalize(JsonSerializer.Deserialize<AgentConfig>("""
            {
              "statusBar": { "lowResourceIdle": true },
              "pages": [{ "id": "p", "title": "P", "enabled": true, "widgets": [] }],
              "rules": [{ "id": "hot", "enabled": true, "when": "cpu-temp-above", "value": 85 }]
            }
            """, ConfigStore.ReadOpts)!);
        Assert.True(SystemMonitor.ShouldSampleTempsNow(withTempRule, panelReading: false, displayAsleep: true));

        // Opting out of lowResourceIdle restores always-on sampling
        withGpuAndTemp.StatusBar.LowResourceIdle = false;
        Assert.True(SystemMonitor.ShouldSampleGpuNow(withGpuAndTemp, panelReading: false, displayAsleep: false));
        Assert.True(SystemMonitor.ShouldSampleTempsNow(withGpuAndTemp, panelReading: false, displayAsleep: false));
    }

#if !WINDOWS
    [Fact]
    public void MacMenuBarUiRefreshSlowsDownWhenIdleOrAsleep()
    {
        var cfg = new StatusBarConfig { Enabled = true, IntervalSec = 4 };
        Assert.Equal(10_000, MacMenuBar.ComputeUiRefreshMs(displayAsleep: true, popoverOpen: true, cfg));
        Assert.Equal(2_000, MacMenuBar.ComputeUiRefreshMs(displayAsleep: false, popoverOpen: true, cfg));
        Assert.Equal(4_000, MacMenuBar.ComputeUiRefreshMs(displayAsleep: false, popoverOpen: false, cfg));
        Assert.Equal(10_000, MacMenuBar.ComputeUiRefreshMs(displayAsleep: false, popoverOpen: false, new StatusBarConfig { Enabled = false }));
    }
#endif
}
