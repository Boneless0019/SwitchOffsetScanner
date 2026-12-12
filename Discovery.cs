using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SwitchOffsetScanner;

/// <summary>A Switch that answered on the network, or the plain reason one didn't work.</summary>
public sealed record FoundSwitch(string Ip, int Port, GameInfo? Info, string? Problem)
{
    public bool Usable => Problem is null;

    public string Summary => Info switch
    {
        null => Problem ?? "",
        { GameRunning: false } => "No game open right now",
        { DisplayVersion: { } v } => $"Running {Info.GameName} {v}",
        _ => $"Running {Info.GameName}",
    };
}

/// <summary>
/// Finds Switches running sys-botbase on the local network, so setup doesn't
/// start with "type your Switch's IP address".
/// </summary>
public static class Discovery
{
    public const int DefaultPort = 6000;

    private const int PortTimeoutMs = 600;
    private const int Parallel = 64;

    /// <summary>
    /// Every address on this PC's local networks (up to /22, so at most 1,022
    /// hosts per network), skipping this PC's own addresses.
    /// </summary>
    public static IReadOnlyList<string> LocalAddresses()
    {
        var mine = new HashSet<string>();
        var hosts = new List<string>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                continue;

            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null)
                    continue;
                mine.Add(ua.Address.ToString());
                hosts.AddRange(HostsIn(ua.Address, ua.IPv4Mask));
            }
        }

        return hosts.Where(h => !mine.Contains(h)).Distinct().ToList();
    }

    /// <summary>The usable host addresses of a network, capped at a /22.</summary>
    public static IEnumerable<string> HostsIn(IPAddress address, IPAddress mask)
    {
        var a = ToUInt(address);
        var m = ToUInt(mask);
        // Link-local (169.254.x.x) means no real network; a wide mask would be a huge scan.
        if ((a & 0xFFFF0000) == 0xA9FE0000)
            yield break;
        if (m < 0xFFFFFC00) m = 0xFFFFFC00;

        var network = a & m;
        var broadcast = network | ~m;
        for (var h = network + 1; h < broadcast; h++)
            yield return FromUInt(h).ToString();
    }

    /// <summary>
    /// Knocks on the sys-botbase port of each address, then asks each one that
    /// opens what it is. Slow addresses are given up on quickly.
    /// </summary>
    public static async Task<IReadOnlyList<FoundSwitch>> ScanAsync(
        IReadOnlyList<string> addresses,
        int port,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken token)
    {
        var open = new List<string>();
        var done = 0;
        using var gate = new SemaphoreSlim(Parallel);

        var knocks = addresses.Select(async ip =>
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (await PortOpenAsync(ip, port, token).ConfigureAwait(false))
                    lock (open) open.Add(ip);
            }
            finally
            {
                gate.Release();
                progress?.Report((Interlocked.Increment(ref done), addresses.Count));
            }
        });
        await Task.WhenAll(knocks).ConfigureAwait(false);

        var found = new List<FoundSwitch>();
        foreach (var ip in open.OrderBy(ip => ToUInt(IPAddress.Parse(ip))))
            found.Add(await ProbeAsync(ip, port, token).ConfigureAwait(false));
        return found;
    }

    private static async Task<bool> PortOpenAsync(string ip, int port, CancellationToken token)
    {
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(PortTimeoutMs);
        try
        {
            await tcp.ConnectAsync(ip, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks one address properly and explains any problem in plain words.
    /// Used both for scan results and for an address typed by hand.
    /// </summary>
    public static async Task<FoundSwitch> ProbeAsync(string ip, int port, CancellationToken token)
    {
        ip = ip.Trim();
        // IPAddress.TryParse accepts shorthand like "192.168.1" (= 192.168.0.1), which
        // is almost always a typo here, so insist on the four numbers people copy
        // from the Switch's own screen.
        if (ip.Split('.').Length != 4 || !IPAddress.TryParse(ip, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
            return new FoundSwitch(ip, port, null,
                "That doesn't look like a Switch address. It should be four numbers with dots, like 192.168.1.42.");

        using var client = new SysBotClient();
        try
        {
            await client.ConnectAsync(ip, port, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            return new FoundSwitch(ip, port, null, Plain.CantConnect(ip, ex));
        }

        try
        {
            var info = await GameInfo.ReadAsync(client, token).ConfigureAwait(false);
            if (info.BotbaseTooOld)
                return new FoundSwitch(ip, port, info, Plain.BotbaseTooOld(info.BotbaseVersion!));
            return new FoundSwitch(ip, port, info, null);
        }
        catch (TimeoutException)
        {
            return new FoundSwitch(ip, port, null, Plain.NotSysBotbase(ip));
        }
        catch (IOException ex)
        {
            return new FoundSwitch(ip, port, null, Plain.ConnectionDropped(ex));
        }
    }

    private static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt(uint v)
        => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
}
