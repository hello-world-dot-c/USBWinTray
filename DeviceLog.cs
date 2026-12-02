namespace USBWinTray;

/// <summary>One line of the device log. <see cref="Node"/> is the name of the tree node the line is about, if any.</summary>
public sealed record LogEntry(DateTime Time, string Text, string? Node, bool Gone);

/// <summary>
/// Everything that changed while the app runs: servers, hubs and devices appearing and disappearing, devices being taken
/// or released, a client that stops answering. It is filled by comparing each new state with the previous one, lives only in
/// memory and is not kept across restarts. The Device Manager shows it; it keeps filling while that window is closed.
/// </summary>
public sealed class DeviceLog
{
    public const int MaxEntries = 2000;

    private readonly List<LogEntry> _entries = new();
    public IReadOnlyList<LogEntry> Entries => _entries;

    public event Action<LogEntry>? Added;
    public event Action? Cleared;

    public void Add(string text, string? node = null, bool gone = false)
    {
        var entry = new LogEntry(DateTime.Now, text, node, gone);
        _entries.Add(entry);
        if (_entries.Count > MaxEntries) _entries.RemoveRange(0, _entries.Count - MaxEntries);
        Added?.Invoke(entry);
    }

    public void Clear() { _entries.Clear(); Cleared?.Invoke(); }

    // ---- VirtualHere servers and devices ---------------------------------------------------------------------------

    private UsbState? _lastVh;
    private bool _vhSeen, _vhUp;

    /// <summary>Call with every polled state (null when the client cannot be reached).</summary>
    public void NoteVh(UsbState? now)
    {
        if (now == null)
        {
            if (_vhUp) { _vhUp = false; Add("VirtualHere client is not reachable"); }
            return;
        }
        if (!_vhSeen)
        {
            _vhSeen = _vhUp = true;
            _lastVh = now;
            Add($"Started: {now.Servers.Count} server(s), {now.AllDevices.Count()} device(s)");
            return;
        }
        if (!_vhUp) { _vhUp = true; Add("VirtualHere client is reachable again"); }
        DiffServers(_lastVh!, now);
        _lastVh = now;
    }

    // ---- USB/IP servers and devices --------------------------------------------------------------------------------

    private UsbState? _lastIp;

    /// <summary>Call with every refresh of the USB/IP servers (an empty list if there are none).</summary>
    public void NoteUsbIp(IReadOnlyList<UsbServer> servers)
    {
        var now = new UsbState { Servers = servers.ToList() };
        if (_lastIp == null)
        {
            _lastIp = now;
            if (servers.Count > 0) Add($"USB/IP: {servers.Count} server(s), {now.AllDevices.Count()} device(s)");
            return;
        }
        DiffServers(_lastIp, now);
        _lastIp = now;
    }

    private void DiffServers(UsbState old, UsbState now)
    {
        var oldServers = old.Servers.GroupBy(s => s.Serial).ToDictionary(g => g.Key, g => g.First());
        var newServers = now.Servers.GroupBy(s => s.Serial).ToDictionary(g => g.Key, g => g.First());

        foreach (var s in now.Servers)
        {
            var node = "s:" + s.Serial;
            if (!oldServers.TryGetValue(s.Serial, out var o))
            {
                Add($"Server \"{s.Title}\" appeared" + (s.Connected ? "" : " (not connected)") + (s.Devices.Count > 0 ? $" with {s.Devices.Count} device(s)" : ""), node);
                foreach (var d in s.Devices.Where(d => HolderNote(d) != null))      // already claimed, e.g. by auto-use
                    Add($"\"{d.DisplayName}\" is {HolderNote(d)}", "d:" + d.Address);
                continue;
            }
            if (o.Connected != s.Connected)
                Add($"Server \"{s.Title}\" {(s.Connected ? "connected" : "disconnected")}" + (!s.Connected && s.ErrorText.Length > 0 ? $" ({s.ErrorText})" : ""), node);
            if (o.Name != s.Name) Add($"Server \"{o.Title}\" renamed to \"{s.Title}\"", node);
            DiffDevices(o, s);
        }
        foreach (var o in old.Servers)
            if (!newServers.ContainsKey(o.Serial)) Add($"Server \"{o.Title}\" disappeared", "s:" + o.Serial, gone: true);
    }

    private void DiffDevices(UsbServer old, UsbServer now)
    {
        var oldDevs = old.Devices.GroupBy(d => d.DevId).ToDictionary(g => g.Key, g => g.First());
        var newDevs = now.Devices.GroupBy(d => d.DevId).ToDictionary(g => g.Key, g => g.First());
        foreach (var d in now.Devices)
        {
            var node = "d:" + d.Address;
            if (!oldDevs.TryGetValue(d.DevId, out var o))
            {
                // A device can be claimed (auto-use) before the next poll, so it may show up already in use
                var note = HolderNote(d);
                Add($"Device \"{d.DisplayName}\" appeared on \"{now.Title}\"" + (note != null ? $" ({note})" : ""), node);
                continue;
            }
            if (o.DisplayName != d.DisplayName) Add($"Device \"{o.DisplayName}\" renamed to \"{d.DisplayName}\"", node);
            var change = StateChange(o, d);
            if (change != null) Add(change, node);
        }
        foreach (var o in old.Devices)
            if (!newDevs.ContainsKey(o.DevId)) Add($"Device \"{o.DisplayName}\" disappeared from \"{now.Title}\"", "d:" + o.Address, gone: true);
    }

    /// <summary>"in use by you" / "in use by Alex at LAB-PC" for a device that is held, null for a free one.</summary>
    private static string? HolderNote(UsbDevice d) => d.State switch
    {
        DeviceState.InUseByMe => "in use by you",
        DeviceState.InUseByOther => "in use by " + (d.HolderText.Length > 0 ? d.HolderText : "another client"),
        DeviceState.Connecting => "connecting",
        _ => null,
    };

    private static string? StateChange(UsbDevice o, UsbDevice n)
    {
        if (o.State == n.State && o.HolderText == n.HolderText) return null;
        var name = n.DisplayName;
        var holder = n.HolderText.Length > 0 ? n.HolderText : "another client";
        return (o.State, n.State) switch
        {
            (_, DeviceState.InUseByMe) => $"\"{name}\" is now used by you",
            (DeviceState.InUseByMe, DeviceState.Available) => $"\"{name}\" was released",
            (_, DeviceState.InUseByOther) => $"\"{name}\" is now in use by {holder}",
            (DeviceState.InUseByOther, DeviceState.Available) => $"\"{name}\" is free again (was in use by {(o.HolderText.Length > 0 ? o.HolderText : "another client")})",
            (_, DeviceState.Connecting) => $"\"{name}\" is connecting",
            _ => $"\"{name}\" is now {n.State}",
        };
    }

    // ---- the PC's own USB tree -------------------------------------------------------------------------------------

    /// <summary>Call with every scan of the local USB tree; <paramref name="prev"/> is null for the first scan.</summary>
    public void NoteLocal(IReadOnlyList<LocalUsbNode>? prev, IReadOnlyList<LocalUsbNode> now)
    {
        var current = Flatten(now).ToList();
        if (prev == null)
        {
            Add($"Local USB: {current.Count(n => n.Kind != LocalKind.Device)} hub(s), {current.Count(n => n.Kind == LocalKind.Device)} device(s)");
            return;
        }
        var before = new Dictionary<string, LocalUsbNode>();
        foreach (var n in Flatten(prev)) before.TryAdd(n.InstanceId, n);
        var after = new HashSet<string>(current.Select(n => n.InstanceId));

        foreach (var n in current)
            if (!before.ContainsKey(n.InstanceId))
                Add($"Local USB: {Word(n)} \"{n.Name}\" connected" + (n.Parent != null ? $" (on {n.Parent.Name})" : ""), "u:" + n.InstanceId);
        foreach (var n in before.Values)
            if (!after.Contains(n.InstanceId))
                Add($"Local USB: {Word(n)} \"{n.Name}\" disconnected", "u:" + n.InstanceId, gone: true);
    }

    private static string Word(LocalUsbNode n) => n.Kind switch { LocalKind.RootHub => "root hub", LocalKind.Hub => "hub", _ => "device" };

    private static IEnumerable<LocalUsbNode> Flatten(IEnumerable<LocalUsbNode> nodes)
    {
        foreach (var n in nodes)
        {
            yield return n;
            foreach (var c in Flatten(n.Children)) yield return c;
        }
    }
}
