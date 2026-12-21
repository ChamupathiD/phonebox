using System.Net.NetworkInformation;

namespace PhoneBox.Agent;

public sealed record PingSnapshot(string Host, double? Ms, double? AvgMs, double LossPct);

/// <summary>
/// Measures internet latency to <see cref="PingConfig.Host"/> (1.1.1.1 by default) every 5 s; reports the 5-minute
/// average and packet loss. An empty host turns it off (no packets, no snapshot).
/// </summary>
public sealed class PingMonitor(ConfigStore? config = null) : BackgroundService
{
    internal const string DefaultHost = "1.1.1.1";
    private readonly Queue<double?> _samples = new();
    private volatile PingSnapshot? _snap;
    private string? _host;

    public PingSnapshot? Snapshot()
    {
        var snapshot = _snap;
        return snapshot is not null && snapshot.Host == CurrentHost() ? snapshot : null;
    }

    private string? CurrentHost() => config is null ? DefaultHost : config.Get().Ping.Host;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var ping = new Ping();
        while (!ct.IsCancellationRequested)
        {
            var cur = config?.Get();
            var host = cur is null ? DefaultHost : cur.Ping.Host;
            if (host != _host)
            {
                // a new target (or none): the average and the loss must not mix two hosts
                _host = host;
                _samples.Clear();
                _snap = null;
            }
            var lowRes = cur?.StatusBar.LowResourceIdle != false;
            var wanted = cur is null
                || cur.Rules.Any(r => r.Enabled && r.Uses("ping-above"))
                || cur.Widgets(enabledPagesOnly: true).Any(w => w.Type is "stat" or "chart" or "meters" or "html" or "clock");
            if (!string.IsNullOrEmpty(host) && (wanted || !lowRes)) Sample(await PingOnce(ping, host), host);
            await Task.Delay(lowRes ? 15_000 : 5_000, ct);
        }
    }

    private static async Task<double?> PingOnce(Ping ping, string host)
    {
        try
        {
            var r = await ping.SendPingAsync(host, 2000);
            return r.Status == IPStatus.Success ? r.RoundtripTime : null;
        }
        catch { return null; }
    }

    internal void Sample(double? ms, string host)
    {
        _samples.Enqueue(ms);
        while (_samples.Count > 60) _samples.Dequeue();
        var ok = _samples.Where(s => s is not null).Select(s => s!.Value).ToList();
        _snap = new PingSnapshot(host, ms, ok.Count > 0 ? Math.Round(ok.Average(), 1) : null,
            Math.Round(100.0 * (_samples.Count - ok.Count) / _samples.Count, 1));
    }
}
