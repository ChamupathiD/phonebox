using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// Native macOS power, battery health, USB-C PD adapter, and on-demand per-app energy monitor.
/// Reads IOKit <c>AppleSmartBattery</c> (both macOS 26/27 nested <c>BatteryData</c> and legacy keys, with
/// strict <c>IOObjectRelease</c>/<c>CFRelease</c> cleanup) plus persistent <c>AppleSMC</c> power rails
/// (<c>PSTR</c>, <c>PDTR</c>, <c>PPBR</c>, <c>PHPC</c>/<c>PHPS</c>, <c>PDBR</c>/<c>PBLR</c>/<c>PBwo</c>, <c>TB0T</c>)
/// in ~0.2 ms with zero child processes.
/// </summary>
internal sealed class MacPowerMonitor : IDisposable
{
    private const int MaxHistorySamples = 60;

    private readonly Lock _lock = new();
    private readonly BrightnessSensorTracker _brightness = new();
    private readonly Queue<PowerHistorySample> _history = new(MaxHistorySamples);
    private readonly BatteryHealthStore _healthStore;
    private readonly SemaphoreSlim _energyScanLock = new(1, 1);

    private SmcPowerReader? _smc;
    private bool _smcUnavailable;
    private volatile MacPowerSnapshot? _latest;
    private volatile IReadOnlyList<ProcessEnergyEntry> _topEnergy = [];
    private long _lastEnergyScanAt;
    private volatile bool _energyScanning;

    public MacPowerMonitor(string? configDir = null)
    {
        var dir = string.IsNullOrWhiteSpace(configDir) ? AppPaths.ConfigDir : configDir;
        _healthStore = new BatteryHealthStore(Path.Combine(dir, "battery-health.json"));
    }

    public MacPowerSnapshot? Latest => _latest;
    public IReadOnlyList<ProcessEnergyEntry> TopEnergyProcesses => _topEnergy;
    public bool IsEnergyScanning => _energyScanning;
    public long LastEnergyScanTick => Volatile.Read(ref _lastEnergyScanAt);
    public IReadOnlyList<BatteryHealthPoint> HealthHistory => _healthStore.Points;
    public string HealthTrendSummary => _healthStore.TrendSummary();

    public IReadOnlyList<PowerHistorySample> HistorySnapshot()
    {
        lock (_lock) return [.. _history];
    }

    /// <summary>
    /// Takes one lightweight native sample (~0.2 ms) on the shared SystemMonitor loop.
    /// Returns null on non-macOS or desktop Macs without a battery AND without SMC power keys.
    /// </summary>
    public MacPowerSnapshot? Sample()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        lock (_lock)
        {
            var io = SmartBatteryReader.Read();
            var smc = ReadSmcUnlocked();
            if (!io.Present && !smc.Available) return _latest = null;

            var snap = MacPowerNormalizer.Compose(io, smc, _brightness);
            _latest = snap;

            if (_history.Count >= MaxHistorySamples) _history.Dequeue();
            _history.Enqueue(new PowerHistorySample(snap.SystemLoadW, snap.SystemInW, snap.BatteryPowerW, snap.IsCharging));

            if (snap.FullChargeMah > 0 && snap.DesignMah > 0)
                _healthStore.RecordIfDue(snap.FullChargeMah, snap.DesignMah, snap.CycleCount);

            return snap;
        }
    }

    /// <summary>
    /// On-demand per-app energy impact sampling via <c>top -l 2 -o power</c> (no root / no helper).
    /// Never polled in the background — invoked only when the user opens the Power tab or clicks Scan.
    /// </summary>
    public async Task<IReadOnlyList<ProcessEnergyEntry>> SampleTopEnergyAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsMacOS()) return [];
        if (!await _energyScanLock.WaitAsync(0, ct))
            return _topEnergy;

        _energyScanning = true;
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/top")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = AppPaths.NeutralCwd,
            };
            foreach (var arg in new[] { "-l", "2", "-o", "power", "-n", "12", "-stats", "pid,command,cpu,mem,power" })
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null) return _topEnergy;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token);
                var parsed = ProcessEnergyParser.ParseTopOutput(stdout, maxCount: 6);
                _topEnergy = parsed;
                Volatile.Write(ref _lastEnergyScanAt, Environment.TickCount64);
                return parsed;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(); } catch { }
                return _topEnergy;
            }
        }
        catch
        {
            return _topEnergy;
        }
        finally
        {
            _energyScanning = false;
            _energyScanLock.Release();
        }
    }

    private MacSmcPowerRaw ReadSmcUnlocked()
    {
        if (_smcUnavailable) return default;
        try
        {
            _smc ??= SmcPowerReader.Open();
            if (_smc is null)
            {
                _smcUnavailable = true;
                return default;
            }
            return _smc.Read();
        }
        catch
        {
            _smc?.Dispose();
            _smc = null;
            return default;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _smc?.Dispose();
            _smc = null;
        }
        _energyScanLock.Dispose();
    }

    // =========================================================================
    // Direct IOKit AppleSmartBattery reader (zero leaks, cached CFString keys)
    // =========================================================================
    private static class SmartBatteryReader
    {
        private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const uint Utf8 = 0x08000100;
        private const nint SInt64 = 4, Float64 = 13;

        private static readonly IntPtr KCurrentCapacity = MakeKey("CurrentCapacity");
        private static readonly IntPtr KMaxCapacity = MakeKey("MaxCapacity");
        private static readonly IntPtr KAppleRawCurrent = MakeKey("AppleRawCurrentCapacity");
        private static readonly IntPtr KAppleRawMax = MakeKey("AppleRawMaxCapacity");
        private static readonly IntPtr KDesignCapacity = MakeKey("DesignCapacity");
        private static readonly IntPtr KBatteryData = MakeKey("BatteryData");
        private static readonly IntPtr KFullChargeCapacity = MakeKey("FullChargeCapacity");
        private static readonly IntPtr KRemainingCapacity = MakeKey("RemainingCapacity");
        private static readonly IntPtr KNominalChargeCapacity = MakeKey("NominalChargeCapacity");
        private static readonly IntPtr KCycleCount = MakeKey("CycleCount");
        private static readonly IntPtr KDesignCycleCount = MakeKey("DesignCycleCount9C");
        private static readonly IntPtr KVoltage = MakeKey("Voltage");
        private static readonly IntPtr KInstantAmperage = MakeKey("InstantAmperage");
        private static readonly IntPtr KAmperage = MakeKey("Amperage");
        private static readonly IntPtr KIsCharging = MakeKey("IsCharging");
        private static readonly IntPtr KFullyCharged = MakeKey("FullyCharged");
        private static readonly IntPtr KExternalConnected = MakeKey("ExternalConnected");
        private static readonly IntPtr KTimeRemaining = MakeKey("TimeRemaining");
        private static readonly IntPtr KAvgTimeToEmpty = MakeKey("AvgTimeToEmpty");
        private static readonly IntPtr KAvgTimeToFull = MakeKey("AvgTimeToFull");
        private static readonly IntPtr KTemperature = MakeKey("Temperature");
        private static readonly IntPtr KPowerTelemetryData = MakeKey("PowerTelemetryData");
        private static readonly IntPtr KSystemLoad = MakeKey("SystemLoad");
        private static readonly IntPtr KSystemPowerIn = MakeKey("SystemPowerIn");
        private static readonly IntPtr KBatteryPower = MakeKey("BatteryPower");
        private static readonly IntPtr KAdapterEfficiencyLoss = MakeKey("AdapterEfficiencyLoss");
        private static readonly IntPtr KAdapterDetails = MakeKey("AdapterDetails");
        private static readonly IntPtr KName = MakeKey("Name");
        private static readonly IntPtr KDescription = MakeKey("Description");
        private static readonly IntPtr KWatts = MakeKey("Watts");
        private static readonly IntPtr KAdapterVoltage = MakeKey("AdapterVoltage");
        private static readonly IntPtr KCurrent = MakeKey("Current");
        private static readonly IntPtr KAdapterPowerTier = MakeKey("AdapterPowerTier");
        private static readonly IntPtr KIsWireless = MakeKey("IsWireless");

        public static MacBatteryIoRaw Read()
        {
            uint service = 0;
            IntPtr props = IntPtr.Zero;
            try
            {
                var matching = IOServiceMatching("AppleSmartBattery");
                if (matching == IntPtr.Zero) return default;
                service = IOServiceGetMatchingService(0, matching);
                if (service == 0) return default;

                if (IORegistryEntryCreateCFProperties(service, out props, IntPtr.Zero, 0) != 0 || props == IntPtr.Zero)
                    return default;
                if (CFGetTypeID(props) != CFDictionaryGetTypeID())
                    return default;

                var batData = ReadDict(props, KBatteryData);
                var ptd = ReadDict(props, KPowerTelemetryData);
                var adapter = ReadDict(props, KAdapterDetails);

                return new MacBatteryIoRaw(
                    Present: true,
                    CurrentCapacityPct: ReadInt(props, KCurrentCapacity) ?? 0,
                    MaxCapacityPct: ReadInt(props, KMaxCapacity) ?? 0,
                    TopRawCurrentMah: ReadInt(props, KAppleRawCurrent) ?? 0,
                    TopRawMaxMah: ReadInt(props, KAppleRawMax) ?? 0,
                    TopDesignMah: ReadInt(props, KDesignCapacity) ?? 0,
                    NestedRemainingMah: batData != IntPtr.Zero
                        ? (ReadInt(batData, KRemainingCapacity) ?? ReadInt(batData, KAppleRawCurrent) ?? 0)
                        : 0,
                    NestedFullChargeMah: batData != IntPtr.Zero
                        ? (ReadInt(batData, KFullChargeCapacity) ?? ReadInt(batData, KAppleRawMax) ?? 0)
                        : 0,
                    NestedDesignMah: batData != IntPtr.Zero ? (ReadInt(batData, KDesignCapacity) ?? 0) : 0,
                    NestedNominalMah: batData != IntPtr.Zero ? (ReadInt(batData, KNominalChargeCapacity) ?? 0) : 0,
                    CycleCount: ReadInt(props, KCycleCount) ?? 0,
                    DesignCycleCount: ReadInt(props, KDesignCycleCount) ?? 1000,
                    VoltageMv: ReadInt(props, KVoltage) ?? 0,
                    InstantAmperageMa: ReadLong(props, KInstantAmperage) ?? 0,
                    AmperageMa: ReadLong(props, KAmperage) ?? 0,
                    IsCharging: ReadBool(props, KIsCharging) ?? false,
                    FullyCharged: ReadBool(props, KFullyCharged) ?? false,
                    ExternalConnected: ReadBool(props, KExternalConnected) ?? false,
                    TimeRemainingMin: ReadInt(props, KTimeRemaining) ?? -1,
                    AvgTimeToEmptyMin: ReadInt(props, KAvgTimeToEmpty) ?? -1,
                    AvgTimeToFullMin: ReadInt(props, KAvgTimeToFull) ?? -1,
                    TemperatureCentiC: ReadInt(props, KTemperature) ?? 0,
                    HasPowerTelemetry: ptd != IntPtr.Zero,
                    TelemetrySystemLoadMw: ptd != IntPtr.Zero ? (ReadLong(ptd, KSystemLoad) ?? 0) : 0,
                    TelemetrySystemPowerInMw: ptd != IntPtr.Zero ? (ReadLong(ptd, KSystemPowerIn) ?? 0) : 0,
                    TelemetryBatteryPowerMw: ptd != IntPtr.Zero ? (ReadLong(ptd, KBatteryPower) ?? 0) : 0,
                    TelemetryEfficiencyLossMw: ptd != IntPtr.Zero ? (ReadLong(ptd, KAdapterEfficiencyLoss) ?? 0) : 0,
                    AdapterName: adapter != IntPtr.Zero ? ReadString(adapter, KName) : null,
                    AdapterDescription: adapter != IntPtr.Zero ? ReadString(adapter, KDescription) : null,
                    AdapterRatedW: adapter != IntPtr.Zero ? (ReadInt(adapter, KWatts) ?? 0) : 0,
                    AdapterVoltageMv: adapter != IntPtr.Zero ? (ReadInt(adapter, KAdapterVoltage) ?? 0) : 0,
                    AdapterCurrentMa: adapter != IntPtr.Zero ? (ReadInt(adapter, KCurrent) ?? 0) : 0,
                    AdapterPowerTier: adapter != IntPtr.Zero ? (ReadInt(adapter, KAdapterPowerTier) ?? 0) : 0,
                    AdapterIsWireless: adapter != IntPtr.Zero && (ReadBool(adapter, KIsWireless) ?? false));
            }
            catch
            {
                return default;
            }
            finally
            {
                if (props != IntPtr.Zero) CFRelease(props);
                if (service != 0) IOObjectRelease(service);
            }
        }

        private static IntPtr MakeKey(string s) =>
            OperatingSystem.IsMacOS() ? CFStringCreateWithCString(IntPtr.Zero, s, Utf8) : IntPtr.Zero;

        private static IntPtr ReadDict(IntPtr dict, IntPtr key)
        {
            if (dict == IntPtr.Zero || key == IntPtr.Zero) return IntPtr.Zero;
            var val = CFDictionaryGetValue(dict, key);
            return val != IntPtr.Zero && CFGetTypeID(val) == CFDictionaryGetTypeID() ? val : IntPtr.Zero;
        }

        private static bool? ReadBool(IntPtr dict, IntPtr key)
        {
            if (dict == IntPtr.Zero || key == IntPtr.Zero) return null;
            var val = CFDictionaryGetValue(dict, key);
            if (val == IntPtr.Zero) return null;
            var tid = CFGetTypeID(val);
            if (tid == CFBooleanGetTypeID()) return CFBooleanGetValue(val);
            if (tid == CFNumberGetTypeID() && CFNumberGetInt64(val, SInt64, out var n)) return n != 0;
            return null;
        }

        private static long? ReadLong(IntPtr dict, IntPtr key)
        {
            if (dict == IntPtr.Zero || key == IntPtr.Zero) return null;
            var val = CFDictionaryGetValue(dict, key);
            if (val == IntPtr.Zero || CFGetTypeID(val) != CFNumberGetTypeID()) return null;
            if (CFNumberGetInt64(val, SInt64, out var i)) return i;
            if (CFNumberGetDouble(val, Float64, out var d) && double.IsFinite(d)) return (long)Math.Round(d);
            return null;
        }

        private static int? ReadInt(IntPtr dict, IntPtr key) =>
            ReadLong(dict, key) is { } v ? (int)Math.Clamp(v, int.MinValue, int.MaxValue) : null;

        private static string? ReadString(IntPtr dict, IntPtr key)
        {
            if (dict == IntPtr.Zero || key == IntPtr.Zero) return null;
            var val = CFDictionaryGetValue(dict, key);
            if (val == IntPtr.Zero || CFGetTypeID(val) != CFStringGetTypeID()) return null;
            var cap = CFStringGetMaximumSizeForEncoding(CFStringGetLength(val), Utf8);
            if (cap <= 0 || cap > 4096) return null;
            var buf = new byte[(int)cap + 1];
            if (!CFStringGetCString(val, buf, buf.Length, Utf8)) return null;
            var len = Array.IndexOf(buf, (byte)0);
            return Encoding.UTF8.GetString(buf, 0, len < 0 ? buf.Length : len);
        }

        [DllImport(IOKit)] private static extern IntPtr IOServiceMatching([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(IOKit)] private static extern uint IOServiceGetMatchingService(uint mainPort, IntPtr matching);
        [DllImport(IOKit)] private static extern int IORegistryEntryCreateCFProperties(uint entry, out IntPtr properties, IntPtr allocator, uint options);
        [DllImport(IOKit)] private static extern int IOObjectRelease(uint obj);

        [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
        [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(IntPtr value);
        [DllImport(CoreFoundation)] private static extern nuint CFDictionaryGetTypeID();
        [DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
        [DllImport(CoreFoundation)] private static extern nuint CFNumberGetTypeID();
        [DllImport(CoreFoundation)] private static extern nuint CFBooleanGetTypeID();
        [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);
        [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool CFBooleanGetValue(IntPtr boolean);
        [DllImport(CoreFoundation, EntryPoint = "CFNumberGetValue")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool CFNumberGetInt64(IntPtr number, nint type, out long value);
        [DllImport(CoreFoundation, EntryPoint = "CFNumberGetValue")] [return: MarshalAs(UnmanagedType.U1)] private static extern bool CFNumberGetDouble(IntPtr number, nint type, out double value);
        [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool CFStringGetCString(IntPtr value, [Out] byte[] buffer, nint bufferSize, uint encoding);
        [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(IntPtr value);
        [DllImport(CoreFoundation)] private static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr value);
    }

    // =========================================================================
    // Persistent AppleSMC power-rail reader with cached KeyInfo (0.1 ms / read)
    // =========================================================================
    private sealed class SmcPowerReader : IDisposable
    {
        private const int StructSize = 80;
        private const uint HandleYpcEvent = 2;
        private const byte CmdReadKey = 5, CmdReadKeyInfo = 9;
        private static readonly bool IsArm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

        private readonly Dictionary<uint, (uint Size, uint Type, bool Missing)> _keyCache = new(16);
        private uint _conn;

        private static readonly uint KPstr = AppleSmc.FourCc("PSTR");
        private static readonly uint KPdtr = AppleSmc.FourCc("PDTR");
        private static readonly uint KPpbr = AppleSmc.FourCc("PPBR");
        private static readonly uint KPhpc = AppleSmc.FourCc("PHPC");
        private static readonly uint KPhps = AppleSmc.FourCc("PHPS");
        private static readonly uint KPdbr = AppleSmc.FourCc("PDBR");
        private static readonly uint KPblr = AppleSmc.FourCc("PBLR");
        private static readonly uint KPbwo = AppleSmc.FourCc("PBwo");
        private static readonly uint KTb0t = AppleSmc.FourCc("TB0T");
        private static readonly uint KB0te = AppleSmc.FourCc("B0TE");
        private static readonly uint KB0tf = AppleSmc.FourCc("B0TF");
        private static readonly uint KChcc = AppleSmc.FourCc("CHCC");

        private SmcPowerReader(uint conn) => _conn = conn;

        public static SmcPowerReader? Open()
        {
            if (!OperatingSystem.IsMacOS()) return null;
            var svc = IOServiceGetMatchingService(0, IOServiceMatching("AppleSMC"));
            if (svc == 0) return null;
            try
            {
                if (IOServiceOpen(svc, mach_task_self(), 0, out var conn) != 0 || conn == 0) return null;
                return new SmcPowerReader(conn);
            }
            finally { IOObjectRelease(svc); }
        }

        public MacSmcPowerRaw Read()
        {
            var pstr = ReadNumeric(KPstr);
            var pdtr = ReadNumeric(KPdtr);
            var ppbr = ReadNumeric(KPpbr);
            var phpc = ReadNumeric(KPhpc);
            var phps = phpc is >= 0.1 ? null : ReadNumeric(KPhps);
            var screen = MacPowerNormalizer.PickScreenPower([
                ReadNumeric(KPdbr),
                ReadNumeric(KPblr),
                ReadNumeric(KPbwo),
            ]);
            var temp = ReadNumeric(KTb0t);
            var b0te = ReadNumeric(KB0te);
            var b0tf = ReadNumeric(KB0tf);
            var chcc = ReadNumeric(KChcc);

            var any = pstr is not null || pdtr is not null || ppbr is not null || temp is not null;
            return new MacSmcPowerRaw(
                Available: any,
                SystemTotalW: pstr,
                DeliveryRateW: pdtr,
                BatteryRateW: ppbr,
                HeatpipeW: phpc,
                SocRailW: phps,
                ScreenPowerW: screen,
                BatteryTempC: temp,
                TimeToEmptyMin: b0te,
                TimeToFullMin: b0tf,
                ChargingFlag: chcc);
        }

        private double? ReadNumeric(uint key)
        {
            if (!_keyCache.TryGetValue(key, out var info))
            {
                var q = new byte[StructSize];
                BinaryPrimitives.WriteUInt32LittleEndian(q, key);
                q[42] = CmdReadKeyInfo;
                var resp = Call(q);
                if (resp is null || resp[40] != 0)
                {
                    _keyCache[key] = (0, 0, true);
                    return null;
                }
                var sz = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(28));
                var dt = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(32));
                var missing = sz is 0 or > 32 || dt == 0;
                info = (sz, dt, missing);
                _keyCache[key] = info;
            }
            if (info.Missing) return null;

            var input = new byte[StructSize];
            BinaryPrimitives.WriteUInt32LittleEndian(input, key);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(28), info.Size);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(32), info.Type);
            input[42] = CmdReadKey;
            var output = Call(input);
            if (output is null || output[40] != 0) return null;

            return DecodeSmcValue(info.Type, output.AsSpan(48, (int)info.Size), IsArm64);
        }

        internal static double? DecodeSmcValue(uint dataType, ReadOnlySpan<byte> bytes, bool isArm64)
        {
            var typeStr = AppleSmc.KeyName(dataType).Trim();
            switch (typeStr)
            {
                case "flt":
                    return bytes.Length >= 4 ? BinaryPrimitives.ReadSingleLittleEndian(bytes) : null;
                case "ui8":
                case "flag":
                    return bytes.Length >= 1 ? bytes[0] : null;
                case "si8":
                    return bytes.Length >= 1 ? (sbyte)bytes[0] : null;
                case "ui16":
                    if (bytes.Length < 2) return null;
                    return isArm64
                        ? BinaryPrimitives.ReadUInt16LittleEndian(bytes)
                        : BinaryPrimitives.ReadUInt16BigEndian(bytes);
                case "si16":
                    if (bytes.Length < 2) return null;
                    return isArm64
                        ? BinaryPrimitives.ReadInt16LittleEndian(bytes)
                        : BinaryPrimitives.ReadInt16BigEndian(bytes);
                case "ui32":
                    if (bytes.Length < 4) return null;
                    return isArm64
                        ? BinaryPrimitives.ReadUInt32LittleEndian(bytes)
                        : BinaryPrimitives.ReadUInt32BigEndian(bytes);
                case "si32":
                    if (bytes.Length < 4) return null;
                    return isArm64
                        ? BinaryPrimitives.ReadInt32LittleEndian(bytes)
                        : BinaryPrimitives.ReadInt32BigEndian(bytes);
                default:
                    return DecodeFixedPoint(typeStr, bytes);
            }
        }

        private static double? DecodeFixedPoint(string fp, ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 2) return null;
            (double div, bool signed) = fp switch
            {
                "fp1f" => (32768.0, false),
                "fp2e" => (16384.0, false),
                "fp3d" => (8192.0, false),
                "fp4c" => (4096.0, false),
                "fp5b" => (2048.0, false),
                "fp6a" => (1024.0, false),
                "fp79" => (512.0, false),
                "fp88" => (256.0, false),
                "fpa6" => (64.0, false),
                "fpc4" => (16.0, false),
                "fpe2" => (4.0, false),
                "sp1e" => (16384.0, true),
                "sp2d" => (8192.0, true),
                "sp3c" => (4096.0, true),
                "sp4b" => (2048.0, true),
                "sp5a" => (1024.0, true),
                "sp69" => (512.0, true),
                "sp78" => (256.0, true),
                "sp87" => (128.0, true),
                "sp96" => (64.0, true),
                "spa5" => (32.0, true),
                "spb4" => (16.0, true),
                "spf0" => (1.0, true),
                _ => (0.0, false),
            };
            if (div <= 0) return null;
            var raw = BinaryPrimitives.ReadUInt16BigEndian(bytes);
            return signed ? (short)raw / div : raw / div;
        }

        private byte[]? Call(byte[] input)
        {
            var output = new byte[StructSize];
            nuint outSize = StructSize;
            return _conn != 0 && IOConnectCallStructMethod(_conn, HandleYpcEvent, input, StructSize, output, ref outSize) == 0 ? output : null;
        }

        public void Dispose()
        {
            if (_conn != 0) IOServiceClose(_conn);
            _conn = 0;
        }

        private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
        [DllImport(IOKit)] private static extern IntPtr IOServiceMatching([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(IOKit)] private static extern uint IOServiceGetMatchingService(uint mainPort, IntPtr matching);
        [DllImport(IOKit)] private static extern int IOServiceOpen(uint service, uint owningTask, uint type, out uint connect);
        [DllImport(IOKit)] private static extern int IOServiceClose(uint connect);
        [DllImport(IOKit)] private static extern int IOObjectRelease(uint obj);
        [DllImport(IOKit)]
        private static extern int IOConnectCallStructMethod(uint connection, uint selector, byte[] input, nuint inputSize, byte[] output, ref nuint outputSize);
        [DllImport("/usr/lib/libSystem.dylib")] private static extern uint mach_task_self();
    }
}
