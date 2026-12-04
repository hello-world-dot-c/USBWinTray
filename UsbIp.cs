using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace USBWinTray;

/// <summary>A USB/IP server the user has added (Tools → Specify servers…).</summary>
public sealed class UsbIpServerConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = UsbIp.DefaultPort;
    public string Name { get; set; } = "";          // empty = show the host

    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => UsbIp.Key(Host, Port);
}

/// <summary>
/// One "auto-use" setting of a USB/IP device: the device is attached by this app whenever it is available. VirtualHere keeps
/// these itself; USB/IP has nothing like it, so they live in this app's settings. The three kinds are the ones VirtualHere offers:
/// "device" (this device, on any port or server), "devicePort" (this device on this port) and "port" (any device on this port).
/// A server's port is its bus id, e.g. "1-1.4", which names the physical socket.
/// </summary>
public sealed class UsbIpAutoUseRule
{
    public string Mode { get; set; } = "";
    public string ServerKey { get; set; } = "";
    public string BusId { get; set; } = "";
    public int VendorId { get; set; }
    public int ProductId { get; set; }
    public string Serial { get; set; } = "";
}

public static class UsbIpAutoUse
{
    public static readonly string[] Modes = { "device", "devicePort", "port" };

    // The serial number is only known once a device has been attached, so it only tells two devices apart when both are known.
    private static bool SameDevice(UsbIpAutoUseRule r, UsbDevice d) =>
        r.VendorId == d.VendorId && r.ProductId == d.ProductId && (r.Serial.Length == 0 || d.Serial.Length == 0 || r.Serial == d.Serial);

    public static bool Matches(UsbIpAutoUseRule r, string serverKey, UsbDevice d) => r.Mode switch
    {
        "device" => SameDevice(r, d),
        "devicePort" => r.ServerKey == serverKey && r.BusId == d.BusId && SameDevice(r, d),
        "port" => r.ServerKey == serverKey && r.BusId == d.BusId,
        _ => false,
    };

    /// <summary>The kinds of auto-use that apply to a device, as the text a device carries in <see cref="UsbDevice.AutoUse"/>.</summary>
    public static string TextFor(IEnumerable<UsbIpAutoUseRule> rules, string serverKey, UsbDevice d)
    {
        var modes = Modes.Where(m => rules.Any(r => r.Mode == m && Matches(r, serverKey, d))).ToList();
        return modes.Count == 0 ? "not-set" : string.Join(",", modes);
    }

    public static UsbIpAutoUseRule Create(string mode, string serverKey, UsbDevice d) => new()
    {
        Mode = mode, ServerKey = mode == "device" ? "" : serverKey, BusId = mode == "device" ? "" : d.BusId,
        VendorId = mode == "port" ? 0 : d.VendorId, ProductId = mode == "port" ? 0 : d.ProductId, Serial = mode == "port" ? "" : d.Serial,
    };
}

public static class UsbIp
{
    public const int DefaultPort = 3240;

    public static string Key(string host, int port) => $"usbip:{host.Trim().ToLowerInvariant()}:{port}";

    /// <summary>Splits "host", "host:3240" or "[::1]:3240" into host and port. False if it is not a valid address.</summary>
    public static bool TryParseAddress(string text, out string host, out int port)
    {
        host = ""; port = DefaultPort;
        text = text.Trim();
        if (text.StartsWith("usbip://", StringComparison.OrdinalIgnoreCase)) text = text[8..].TrimEnd('/');
        if (text.Length == 0 || text.Any(char.IsWhiteSpace)) return false;
        if (text.StartsWith('['))                                   // [IPv6]:port
        {
            int end = text.IndexOf(']');
            if (end < 2) return false;
            host = text[1..end];
            var rest = text[(end + 1)..];
            if (rest.Length == 0) return true;
            return rest[0] == ':' && int.TryParse(rest[1..], out port) && port is > 0 and < 65536;
        }
        int colon = text.LastIndexOf(':');
        if (colon < 0 || text.IndexOf(':') != colon)                // no port, or a bare IPv6 address
        {
            host = text;
            return true;
        }
        host = text[..colon];
        return host.Length > 0 && int.TryParse(text[(colon + 1)..], out port) && port is > 0 and < 65536;
    }

    public static string SpeedText(int speed) => speed switch
    {
        1 => "Low speed (1.5 Mbit/s)",
        2 => "Full speed (12 Mbit/s)",
        3 => "High speed (480 Mbit/s)",
        4 => "Wireless",
        5 => "SuperSpeed (5 Gbit/s)",
        6 => "SuperSpeed+ (10 Gbit/s)",
        _ => "",
    };
}

/// <summary>One device a server offers, as the USB/IP protocol reports it.</summary>
public sealed record UsbIpExported(string Path, string BusId, int BusNum, int DevNum, int Speed, int VendorId, int ProductId,
    int Bcd, int Class, int SubClass, int Protocol, IReadOnlyList<(int Class, int SubClass, int Protocol)> Interfaces);

/// <summary>
/// The USB/IP wire protocol, just enough to ask a server which devices it exports (OP_REQ_DEVLIST). This needs no USB/IP
/// software on this PC; attaching a device does (see <see cref="UsbIpCli"/>).
/// </summary>
public static class UsbIpProtocol
{
    private const ushort Version = 0x0111;
    private const ushort OpReqDevList = 0x8005, OpRepDevList = 0x0005;
    private const int DeviceSize = 312;             // path[256] busid[32] busnum devnum speed vid pid bcd class sub proto cfg ncfg nif

    public static async Task<List<UsbIpExported>> ListAsync(string host, int port, int timeoutMs, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(host, port, cts.Token);
            var stream = tcp.GetStream();
            await stream.WriteAsync(new byte[] { Version >> 8, Version & 0xFF, OpReqDevList >> 8, OpReqDevList & 0xFF, 0, 0, 0, 0 }, cts.Token);

            var head = await ReadExactAsync(stream, 12, cts.Token);        // version, code, status, number of devices
            if (U16(head, 2) != OpRepDevList) throw new InvalidDataException("The server did not answer like a USB/IP server.");
            if (U32(head, 4) != 0) throw new InvalidDataException($"The server refused the request (status {U32(head, 4)}).");
            uint count = U32(head, 8);
            if (count > 1024) throw new InvalidDataException("The server reported an implausible number of devices.");

            var list = new List<UsbIpExported>();
            for (uint i = 0; i < count; i++)
            {
                var d = await ReadExactAsync(stream, DeviceSize, cts.Token);
                int interfaces = d[311];
                var ifs = new List<(int, int, int)>();
                if (interfaces > 0)
                {
                    var raw = await ReadExactAsync(stream, interfaces * 4, cts.Token);
                    for (int k = 0; k < interfaces; k++) ifs.Add((raw[k * 4], raw[k * 4 + 1], raw[k * 4 + 2]));
                }
                list.Add(new UsbIpExported(
                    Path: CString(d, 0, 256), BusId: CString(d, 256, 32),
                    BusNum: (int)U32(d, 288), DevNum: (int)U32(d, 292), Speed: (int)U32(d, 296),
                    VendorId: U16(d, 300), ProductId: U16(d, 302), Bcd: U16(d, 304),
                    Class: d[306], SubClass: d[307], Protocol: d[308], Interfaces: ifs));
            }
            return list;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The server did not answer in time.");
        }
    }

    private static async Task<byte[]> ReadExactAsync(Stream s, int count, CancellationToken ct)
    {
        var buf = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(got, count - got), ct);
            if (n <= 0) throw new IOException("The server closed the connection.");
            got += n;
        }
        return buf;
    }

    private static ushort U16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
    private static uint U32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

    private static string CString(byte[] b, int offset, int max)
    {
        int end = Array.IndexOf(b, (byte)0, offset, max);
        return Encoding.UTF8.GetString(b, offset, (end < 0 ? offset + max : end) - offset);
    }

    /// <summary>A short, readable reason for a failed request.</summary>
    public static string Reason(Exception ex) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "Connection refused (is the USB/IP server running?)",
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => "Host not found",
        SocketException { SocketErrorCode: SocketError.TimedOut } => "Connection timed out",
        SocketException se => se.Message,
        TimeoutException te => te.Message,
        _ => ex.Message,
    };
}

/// <summary>A device attached to this PC through the USB/IP client driver (one entry of <c>usbip port</c>).</summary>
public sealed record UsbIpAttached(int Port, string Host, int TcpPort, string BusId, string Vendor, string Product, int VendorId, int ProductId, string Speed);

/// <summary>
/// The usbip-win2 command line client (<c>usbip.exe</c>). It owns the driver, so it is what attaches and detaches devices
/// and tells which devices are attached. It is optional: without it servers and their devices are still listed.
/// </summary>
public static class UsbIpCli
{
    public const string InstallUrl = "https://github.com/vadimgrn/usbip-win2/releases/latest";

    public static string? FindExe(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            if (root.Length == 0) continue;
            var p = Path.Combine(root, "USBip", "usbip.exe");
            if (File.Exists(p)) return p;
        }
        try
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = Path.Combine(dir.Trim().Trim('"'), "usbip.exe");
                if (File.Exists(p)) return p;
            }
        }
        catch { /* a malformed PATH entry */ }
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (var name in key?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var k = key!.OpenSubKey(name);
                if (!((k?.GetValue("DisplayName") as string)?.StartsWith("USBip", StringComparison.OrdinalIgnoreCase) ?? false)) continue;
                var loc = k!.GetValue("InstallLocation") as string;
                if (!string.IsNullOrEmpty(loc) && File.Exists(Path.Combine(loc, "usbip.exe"))) return Path.Combine(loc, "usbip.exe");
            }
        }
        catch { }
        return null;
    }

    /// <summary>Runs usbip.exe without a window. Exit code and everything it printed (output and errors).</summary>
    public static async Task<(int Exit, string Output)> RunAsync(string exe, IEnumerable<string> args, int timeoutMs)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + exe);
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            return (-1, "usbip.exe did not finish in time.");
        }
        return (p.ExitCode, ((await output) + "\n" + (await errors)).Trim());
    }

    private static readonly Regex PortLine = new(@"^\s*Port\s+(\d+)\s*:\s*(?<rest>.*)$", RegexOptions.Compiled);
    private static readonly Regex ProductLine = new(@"^\s*(?<v>.*?)\s+:\s+(?<p>.*?)\s+\((?<vid>[0-9a-fA-F]{4}):(?<pid>[0-9a-fA-F]{4})\)\s*$", RegexOptions.Compiled);
    private static readonly Regex UrlLine = new(@"->\s*usbip://(?<host>.+):(?<svc>[^:/\s]+)/(?<bus>\S+)\s*$", RegexOptions.Compiled);

    /// <summary>Reads the output of <c>usbip port</c>: one block per attached device, with its server address and bus id.</summary>
    public static List<UsbIpAttached> ParsePort(string text)
    {
        var result = new List<UsbIpAttached>();
        int port = 0; string speed = "", vendor = "", product = ""; int vid = 0, pid = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (PortLine.Match(line) is { Success: true } pm)
            {
                port = int.Parse(pm.Groups[1].Value);
                var rest = pm.Groups["rest"].Value;
                int at = rest.IndexOf(" at ", StringComparison.Ordinal);
                speed = at >= 0 ? rest[(at + 4)..].Trim() : "";
                vendor = product = ""; vid = pid = 0;
            }
            else if (port > 0 && UrlLine.Match(line) is { Success: true } um)
            {
                int tcp = int.TryParse(um.Groups["svc"].Value, out var n) ? n : UsbIp.DefaultPort;
                result.Add(new UsbIpAttached(port, um.Groups["host"].Value.Trim('[', ']'), tcp, um.Groups["bus"].Value,
                    Known(vendor, "unknown vendor"), Known(product, "unknown product"), vid, pid, speed));
                port = 0;
            }
            else if (port > 0 && ProductLine.Match(line) is { Success: true } m)
            {
                vendor = m.Groups["v"].Value; product = m.Groups["p"].Value;
                vid = Convert.ToInt32(m.Groups["vid"].Value, 16); pid = Convert.ToInt32(m.Groups["pid"].Value, 16);
            }
        }
        return result;
    }

    /// <summary>Vendor and product names from <c>usbip list -r</c>, by vendor and product id (empty when usbip does not know them).</summary>
    public static Dictionary<(int, int), (string Vendor, string Product)> ParseNames(string text)
    {
        var map = new Dictionary<(int, int), (string, string)>();
        foreach (var raw in text.Split('\n'))
        {
            // "   1-1.4   : Future Technology Devices International, Ltd : unknown product (0403:69c8)"
            var line = raw.TrimEnd('\r');
            int colon = line.IndexOf(':');
            if (colon < 0 || line.Length == 0 || line[0] != ' ' || line.TrimStart().StartsWith(":")) continue;
            var pm = ProductLine.Match(line[(colon + 1)..].Trim());
            if (!pm.Success) continue;
            map[(Convert.ToInt32(pm.Groups["vid"].Value, 16), Convert.ToInt32(pm.Groups["pid"].Value, 16))] =
                (Known(pm.Groups["v"].Value, "unknown vendor"), Known(pm.Groups["p"].Value, "unknown product"));
        }
        return map;
    }

    private static string Known(string name, string unknown) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Equals(unknown, StringComparison.OrdinalIgnoreCase) ? "" : name.Trim();
}

/// <summary>
/// Keeps the USB/IP side current: asks every server which devices it exports, asks the client which are attached, and
/// turns both into <see cref="UsbServer"/>s that look like the VirtualHere ones. Attaching and detaching go through usbip.exe.
/// </summary>
public sealed class UsbIpMonitor
{
    private readonly Settings _settings;
    private string? _exe;
    private DateTime _exeChecked = DateTime.MinValue;
    private bool _busy;
    private readonly Dictionary<string, Poll> _polls = new();
    private readonly Dictionary<string, (DateTime At, HashSet<string> Ips)> _dns = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(int, int), (string Vendor, string Product)> Names = new();
    private readonly HashSet<(int, int)> _nameLookups = new();
    private readonly Dictionary<string, UsbIpExported> _lastExport = new();       // "server/busid" -> what the server last listed (it stops listing a device while it is attached)

    private sealed class Poll { public DateTime Next; public List<UsbIpExported>? Devices; public bool Reachable; public string Error = ""; }
    private sealed record Target(string Host, int Port, string Name, bool Implicit) { public string Key => UsbIp.Key(Host, Port); }

    public UsbIpMonitor(Settings settings) => _settings = settings;

    /// <summary>The servers as of the last refresh: the ones the user added, then ones only known because a device of them is attached.</summary>
    public IReadOnlyList<UsbServer> Servers { get; private set; } = Array.Empty<UsbServer>();
    public bool Ready { get; private set; }                 // the first refresh has finished

    /// <summary>The usbip.exe of the USB/IP client (usbip-win2), or null if there is none on this PC.</summary>
    public string? ExePath
    {
        get
        {
            if (_exe != null && File.Exists(_exe)) return _exe;
            if (DateTime.UtcNow - _exeChecked > TimeSpan.FromSeconds(20) || _exe != null)
            {
                _exeChecked = DateTime.UtcNow;
                _exe = UsbIpCli.FindExe(_settings.UsbIpPath);
            }
            return _exe;
        }
    }

    public const string NotInstalledText =
        "The USB/IP client (usbip-win2) was not found, so devices cannot be attached. Install it from " + UsbIpCli.InstallUrl +
        " or use Tools → Locate usbip.exe….";

    // ---- refreshing ------------------------------------------------------------------------------------------------------

    public async Task RefreshAsync(bool force = false)
    {
        if (_busy) { if (force) _again = true; return; }      // a refresh is running: a forced one runs once more right after it
        _busy = true;
        try
        {
            do
            {
                _again = false;
                await RefreshOnceAsync(force);
                force = true;
            } while (_again);
        }
        finally { _busy = false; }
    }
    private bool _again;

    private async Task RefreshOnceAsync(bool force)
    {
        {
            var exe = ExePath;
            var attached = new List<UsbIpAttached>();
            if (exe != null)
            {
                var r = await UsbIpCli.RunAsync(exe, new[] { "port" }, 8000);
                if (r.Exit == 0) attached = UsbIpCli.ParsePort(r.Output);
                foreach (var a in attached.Where(a => a.VendorId != 0 && (a.Vendor.Length > 0 || a.Product.Length > 0)))
                    Names[(a.VendorId, a.ProductId)] = (a.Vendor, a.Product);
            }

            // which server does each attached device belong to?
            var targets = _settings.UsbIpServers
                .Where(c => c.Host.Trim().Length > 0)
                .Select(c => new Target(c.Host.Trim(), c.Port, c.Name.Trim(), false))
                .GroupBy(t => t.Key).Select(g => g.First()).ToList();       // the same address twice (hand-edited settings) counts once
            var attachedBy = new Dictionary<UsbIpAttached, Target>();
            foreach (var a in attached)
            {
                Target? t = null;
                foreach (var candidate in targets.Where(x => x.Port == a.TcpPort))
                    if (await SameHostAsync(candidate.Host, a.Host)) { t = candidate; break; }
                if (t == null)
                {
                    t = new Target(a.Host, a.TcpPort, "", true);
                    targets.Add(t);
                }
                attachedBy[a] = t;
            }

            await LearnAsync(attachedBy);

            // ask the servers that are due
            var now = DateTime.UtcNow;
            var due = targets.Where(t => force || !_polls.TryGetValue(t.Key, out var p) || now >= p.Next).ToList();
            var polled = await Task.WhenAll(due.Select(async t =>
            {
                try { return (t, devices: await UsbIpProtocol.ListAsync(t.Host, t.Port, 3000), error: ""); }
                catch (Exception ex) when (ex is SocketException or IOException or TimeoutException or InvalidDataException or ArgumentException)
                { return (t, devices: (List<UsbIpExported>?)null, error: UsbIpProtocol.Reason(ex)); }
            }));
            bool remembered = false;
            foreach (var (t, devices, error) in polled)
            {
                if (devices != null)
                    foreach (var e in devices)
                    {
                        var id = t.Key + "/" + e.BusId;
                        _lastExport[id] = e;
                        // keep what is remembered about an attached device in step with what the server says while it is listed
                        if (_settings.UsbIpDevices.TryGetValue(id, out var kept) && kept.VendorId == e.VendorId && kept.ProductId == e.ProductId
                            && (kept.Path != e.Path || kept.Speed != e.Speed || kept.Interfaces != InterfacesText(e)))
                        {
                            kept.Path = e.Path; kept.Speed = e.Speed; kept.Interfaces = InterfacesText(e);
                            remembered = true;
                        }
                    }
                // A server that stops answering keeps the devices it had (shown as not connected) instead of emptying the tree.
                _polls.TryGetValue(t.Key, out var before);
                _polls[t.Key] = new Poll
                {
                    Devices = devices ?? before?.Devices, Reachable = devices != null, Error = error,
                    Next = DateTime.UtcNow.AddSeconds(devices != null ? 5 : 10),
                };
            }
            if (remembered) _settings.Save();
            foreach (var stale in _polls.Keys.Where(k => targets.All(t => t.Key != k)).ToList()) _polls.Remove(stale);

            if (exe != null) await LookUpNamesAsync(exe, targets);

            // A server is only listed while it can be talked to (even if it exports no devices), or while a device of it is attached.
            Servers = targets.Select(t => Build(t, attachedBy.Where(kv => kv.Value == t).Select(kv => kv.Key).ToList()))
                .Where(s => s.Connected || s.Devices.Any(d => d.InUseByMe)).ToList();
            Ready = true;
        }
    }

    /// <summary>usbip.exe knows vendor and product names (the protocol only carries ids); ask it once per unknown id.</summary>
    private async Task LookUpNamesAsync(string exe, List<Target> targets)
    {
        foreach (var t in targets)
        {
            if (!_polls.TryGetValue(t.Key, out var p) || p.Devices == null) continue;
            var unknown = p.Devices.Select(d => (d.VendorId, d.ProductId)).Where(id => !Names.ContainsKey(id) && !_nameLookups.Contains(id)).ToList();
            if (unknown.Count == 0) continue;
            foreach (var id in unknown) _nameLookups.Add(id);
            var args = t.Port == UsbIp.DefaultPort ? new[] { "list", "-r", t.Host } : new[] { "-t", t.Port.ToString(), "list", "-r", t.Host };
            var r = await UsbIpCli.RunAsync(exe, args, 8000);
            if (r.Exit != 0) { foreach (var id in unknown) _nameLookups.Remove(id); continue; }     // try again later
            foreach (var (id, names) in UsbIpCli.ParseNames(r.Output)) Names[id] = names;
        }
    }

    private UsbServer Build(Target t, List<UsbIpAttached> mine)
    {
        _polls.TryGetValue(t.Key, out var poll);
        bool reachable = poll?.Reachable == true;
        var server = new UsbServer
        {
            Kind = ServerKind.UsbIp, Name = t.Name.Length > 0 ? t.Name : t.Host, Host = t.Host, Hostname = t.Host, Port = t.Port,
            ConnectionState = reachable ? 3 : 0, Error = !reachable, ErrorText = poll?.Error ?? "", Serial = t.Key, Implicit = t.Implicit,
        };
        foreach (var e in poll?.Devices ?? new List<UsbIpExported>())
        {
            Names.TryGetValue((e.VendorId, e.ProductId), out var names);
            var d = NewDevice(t, e.BusId, e.VendorId, e.ProductId, names.Vendor, names.Product);
            ApplyExport(d, e);
            server.Devices.Add(d);
        }
        foreach (var a in mine)
        {
            var d = server.Devices.FirstOrDefault(x => x.BusId == a.BusId);
            if (d == null)          // attached, but the server does not (or cannot) list it right now
            {
                Names.TryGetValue((a.VendorId, a.ProductId), out var names);
                d = NewDevice(t, a.BusId, a.VendorId, a.ProductId, a.Vendor.Length > 0 ? a.Vendor : names.Vendor, a.Product.Length > 0 ? a.Product : names.Product);
                server.Devices.Add(d);
            }
            d.State = DeviceState.InUseByMe;
            d.HubPort = a.Port;
            if (d.Speed == 0) d.Speed = SpeedFromText(a.Speed);
            if (_attachStates.TryGetValue($"{t.Key}/{a.BusId}#{a.Port}", out var st)) d.ComPort = st.Com;
        }
        return server;
    }

    private UsbDevice NewDevice(Target t, string busId, int vid, int pid, string vendor, string product)
    {
        if (vendor.Length == 0) vendor = LocalUsb.VendorName(vid);
        var d = new UsbDevice
        {
            Kind = ServerKind.UsbIp, BusId = busId, DevId = busId, Address = $"{t.Host}:{t.Port}/{busId}",
            Vendor = vendor, VendorId = vid, ProductId = pid, State = DeviceState.Available,
            Product = product.Length > 0 ? product : $"{(vendor.Length > 0 ? ShortVendor(vendor) : "USB device")} {vid:X4}:{pid:X4}",
        };
        d.ReleaseAddress = d.Address;
        var id = t.Key + "/" + busId;
        if (_settings.UsbIpNames.TryGetValue(id, out var nick)) d.Nickname = nick;
        // what the device itself reported when it was attached (the same bus id may later hold another device: compare the ids)
        if (_settings.UsbIpDevices.TryGetValue(id, out var own) && own.VendorId == vid && own.ProductId == pid)
        {
            if (own.Product.Length > 0) d.Product = own.Product;
            if (own.Manufacturer.Length > 0) d.Vendor = own.Manufacturer;
            d.Serial = own.Serial;
            d.NameFromDevice = true;
            if (own.Path.Length > 0) d.SysPath = own.Path;
            if (own.Speed > 0) d.Speed = own.Speed;
            if (own.Interfaces.Length > 0) ApplyInterfaces(d, own.Interfaces);
        }
        if (_lastExport.TryGetValue(id, out var seen) && seen.VendorId == vid && seen.ProductId == pid) ApplyExport(d, seen);
        d.AutoUse = UsbIpAutoUse.TextFor(_settings.UsbIpAutoUse, t.Key, d);
        return d;
    }

    // ---- reading what the devices say about themselves -------------------------------------------------------------------

    private sealed class AttachState { public int Tries, ComTries; public bool Verified; public string Com = ""; }
    private readonly Dictionary<string, AttachState> _attachStates = new();     // "server/busid#port" -> progress for this attachment
    private const int MaxReadTries = 10, MaxComTries = 15;

    /// <summary>
    /// The protocol carries only ids, so the real product name and serial number are read from the device's string descriptors
    /// once it is attached. They are remembered, so the device keeps its name after it is detached. Windows needs a moment to
    /// set an attached device up, so a read that finds nothing is repeated on the next refreshes.
    /// </summary>
    private async Task LearnAsync(Dictionary<UsbIpAttached, Target> attachedBy)
    {
        var live = new HashSet<string>();
        bool changed = false;
        foreach (var (a, t) in attachedBy)
        {
            if (a.VendorId == 0) continue;
            var id = t.Key + "/" + a.BusId;
            var slot = id + "#" + a.Port;
            live.Add(slot);
            if (!_attachStates.TryGetValue(slot, out var st)) _attachStates[slot] = st = new AttachState();

            if (!st.Verified && st.Tries < MaxReadTries)
            {
                st.Tries++;
                var read = Task.Run(() => (Info: UsbDescriptors.Read(a.VendorId, a.ProductId, a.Port, out var com), Com: com));
                if (await Task.WhenAny(read, Task.Delay(8000)) != read) continue;          // the device does not answer; try again later
                var (info, comPort) = await read;
                if (info == null) continue;
                st.Verified = true; st.Com = comPort;
                _settings.UsbIpDevices.TryGetValue(id, out var old);
                if (old != null && (old.VendorId != info.VendorId || old.ProductId != info.ProductId)) old = null;
                var seen = _lastExport.TryGetValue(id, out var x) && x.VendorId == a.VendorId && x.ProductId == a.ProductId ? x : null;
                info.Path = seen?.Path ?? old?.Path ?? "";              // only the server knows the path, and it stops listing an attached device
                info.Speed = seen?.Speed ?? SpeedFromText(a.Speed);
                if (info.Interfaces.Length == 0) info.Interfaces = seen != null ? InterfacesText(seen) : old?.Interfaces ?? "";
                if (old == null || old.Manufacturer != info.Manufacturer || old.Product != info.Product || old.Serial != info.Serial
                    || old.Interfaces != info.Interfaces || old.Path != info.Path || old.Speed != info.Speed)
                {
                    _settings.UsbIpDevices[id] = info;
                    changed = true;
                }
            }
            else if (st.Verified && st.ComTries < MaxComTries)       // the driver sets its COM ports up one after the other, so look again for a while
            {
                st.ComTries++;
                st.Com = await Task.Run(() => UsbDescriptors.FindComPort(a.VendorId, a.ProductId, a.Port));
            }
        }
        foreach (var gone in _attachStates.Keys.Where(k => !live.Contains(k)).ToList()) _attachStates.Remove(gone);
        if (changed) _settings.Save();
    }

    private static string InterfacesText(UsbIpExported e) => string.Join(", ", e.Interfaces.Select(i => $"{i.Class:x2}/{i.SubClass:x2}/{i.Protocol:x2}"));

    /// <summary>What the server reports about a device it lists.</summary>
    private static void ApplyExport(UsbDevice d, UsbIpExported e)
    {
        d.SysPath = e.Path; d.Speed = e.Speed;
        d.InterfaceClass = e.Interfaces.Count > 0 ? e.Interfaces[0].Class : e.Class;
        d.InterfaceSubClass = e.Interfaces.Count > 0 ? e.Interfaces[0].SubClass : e.SubClass;
        d.InterfaceProtocol = e.Interfaces.Count > 0 ? e.Interfaces[0].Protocol : e.Protocol;
        d.NumPorts = e.Interfaces.Count;
        d.Interfaces = InterfacesText(e);
    }

    /// <summary>Sets the interface fields from text like "ff/ff/ff, 08/06/50".</summary>
    private static void ApplyInterfaces(UsbDevice d, string text)
    {
        var list = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.Split('/')).Where(p => p.Length == 3).Select(p => (c: Convert.ToInt32(p[0], 16), s: Convert.ToInt32(p[1], 16), p: Convert.ToInt32(p[2], 16))).ToList();
        if (list.Count == 0) return;
        d.Interfaces = text; d.NumPorts = list.Count;
        d.InterfaceClass = list[0].c; d.InterfaceSubClass = list[0].s; d.InterfaceProtocol = list[0].p;
    }

    /// <summary>"High Speed(480Mbps)" as printed by usbip.exe → the protocol's speed number (0 if unknown).</summary>
    private static int SpeedFromText(string text)
    {
        if (text.Contains("Low", StringComparison.OrdinalIgnoreCase)) return 1;
        if (text.Contains("Full", StringComparison.OrdinalIgnoreCase)) return 2;
        if (text.Contains("High", StringComparison.OrdinalIgnoreCase)) return 3;
        if (text.Contains("Wireless", StringComparison.OrdinalIgnoreCase)) return 4;
        if (text.Contains("Super", StringComparison.OrdinalIgnoreCase)) return text.Contains("Plus", StringComparison.OrdinalIgnoreCase) || text.Contains("10000") ? 6 : 5;
        return 0;
    }

    /// <summary>Forgets what was read from a device (it is read again the next time the device is attached).</summary>
    public void Forget(string serverKey, string busId)
    {
        var id = serverKey + "/" + busId;
        _settings.UsbIpDevices.Remove(id);
        foreach (var k in _attachStates.Keys.Where(k => k.StartsWith(id + "#", StringComparison.Ordinal)).ToList()) _attachStates.Remove(k);
    }

    /// <summary>"Future Technology Devices International, Ltd" → "Future Technology Devices International" (for a device with no product name).</summary>
    private static string ShortVendor(string vendor) =>
        Regex.Replace(vendor, @"[,\s]+(Ltd\.?|Inc\.?|Corp\.?|Co\.?|GmbH|LLC|Limited|Corporation)$", "", RegexOptions.IgnoreCase).Trim();

    // ---- actions ---------------------------------------------------------------------------------------------------------

    /// <summary>Attaches a device to this PC. Returns an error text, or an empty string on success.</summary>
    public async Task<string> AttachAsync(UsbServer server, UsbDevice device)
    {
        var exe = ExePath;
        if (exe == null) return NotInstalledText;
        var args = new List<string>();
        if (server.Port != UsbIp.DefaultPort) args.AddRange(new[] { "-t", server.Port.ToString() });
        args.AddRange(new[] { "attach", "-r", server.Host, "-b", device.BusId, "--once" });
        var r = await UsbIpCli.RunAsync(exe, args, 30000);
        return r.Exit == 0 ? "" : (r.Output.Length > 0 ? r.Output : $"usbip.exe failed (exit code {r.Exit}).");
    }

    /// <summary>Detaches an attached device. Returns an error text, or an empty string on success.</summary>
    public async Task<string> DetachAsync(UsbDevice device)
    {
        var exe = ExePath;
        if (exe == null) return NotInstalledText;
        if (device.HubPort <= 0) return "The device is not attached.";
        var r = await UsbIpCli.RunAsync(exe, new[] { "detach", "-p", device.HubPort.ToString() }, 30000);
        return r.Exit == 0 ? "" : (r.Output.Length > 0 ? r.Output : $"usbip.exe failed (exit code {r.Exit}).");
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------

    /// <summary>Two names for the same machine: equal, or resolving to a common address.</summary>
    private async Task<bool> SameHostAsync(string a, string b)
    {
        if (a.Trim().Equals(b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        var ia = await ResolveAsync(a);
        if (ia.Count == 0) return false;
        return (await ResolveAsync(b)).Overlaps(ia);
    }

    private async Task<HashSet<string>> ResolveAsync(string host)
    {
        if (_dns.TryGetValue(host, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(1)) return hit.Ips;
        var ips = new HashSet<string>();
        try
        {
            if (IPAddress.TryParse(host, out var ip)) ips.Add(ip.ToString());
            else
            {
                using var cts = new CancellationTokenSource(2000);
                foreach (var addr in await Dns.GetHostAddressesAsync(host, cts.Token)) ips.Add(addr.ToString());
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException) { }
        _dns[host] = (DateTime.UtcNow, ips);
        return ips;
    }
}
