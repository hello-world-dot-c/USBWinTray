using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace USBWinTray;

/// <summary>Position, size (in 96-dpi units, so it survives a change of display scaling), divider and state of the Device Manager window.</summary>
public sealed class ManagerLayout
{
    public int X { get; set; }
    public int Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double LogShare { get; set; } = 1.0 / 3;       // the log's share of the height below the tree
    public bool Maximized { get; set; }
}

public sealed class Settings
{
    public string? ClientPath { get; set; }
    public bool AutoStartClient { get; set; } = true;
    public bool HideClientWindow { get; set; } = true;
    public bool ShowLocalUsb { get; set; }          // Device Manager: also show this PC's own USB hubs and devices
    public string? UsbIpPath { get; set; }          // usbip.exe of the USB/IP client, if it is not where it is looked for
    public List<UsbIpServerConfig> UsbIpServers { get; set; } = new();
    public Dictionary<string, string> UsbIpNames { get; set; } = new();     // device nicknames: "usbip:host:port/busid" -> name
    public Dictionary<string, UsbDescriptorInfo> UsbIpDevices { get; set; } = new();    // what attached devices reported about themselves, same keys
    public List<UsbIpAutoUseRule> UsbIpAutoUse { get; set; } = new();     // auto-use settings of USB/IP devices (VirtualHere keeps its own)
    public ManagerLayout? ManagerWindow { get; set; }        // where the Device Manager was last, kept across starts

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "USBWinTray", "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
            // first start: take over the settings of VirtualHereTray, the app this one grew out of
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VirtualHereTray", "settings.json");
            if (File.Exists(old)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(old)) ?? new();
        }
        catch { }
        return new();
    }

    public void Save()
    {
        if (Controller.Demo) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

/// <summary>
/// Owns the connections to the VirtualHere client and the USB/IP servers, the polled state, and every action the UI can
/// trigger. Either kind of software may be missing: whatever is available is used, the rest stays out of the way.
/// </summary>
public sealed class Controller
{
    public readonly VhClient Client = new();
    public readonly Settings Settings = Settings.Load();
    public readonly UsbIpMonitor IpMonitor;

    /// <summary>Servers and devices from VirtualHere and USB/IP together. Never null.</summary>
    public UsbState State { get; private set; } = new();
    /// <summary>Why the VirtualHere client cannot be reached (null if it can, or if there is none on this PC).</summary>
    public string? Error { get; private set; }

    private UsbState? _vh;                                  // the last state the VirtualHere client reported (null = not reachable)
    private List<UsbServer> _demoIp = new();
    private string? _vhPath;
    private DateTime _vhPathChecked = DateTime.MinValue;

    public Controller() { IpMonitor = new UsbIpMonitor(Settings); }

    /// <summary>The VirtualHere client is reachable right now.</summary>
    public bool VhOnline => _vh != null;

    /// <summary>There is a VirtualHere client on this PC (found, configured or running), whether or not it is running now.</summary>
    public bool VhInstalled => VhClient.IsBackendRunning() || FindVhPath() != null;

    /// <summary>The USB/IP client (usbip.exe of usbip-win2) is installed.</summary>
    public bool UsbIpInstalled => Demo || IpMonitor.ExePath != null;

    private string? FindVhPath()
    {
        if (_vhPath != null && File.Exists(_vhPath)) return _vhPath;
        if (DateTime.UtcNow - _vhPathChecked > TimeSpan.FromSeconds(30))
        {
            _vhPathChecked = DateTime.UtcNow;
            _vhPath = VhClient.FindBackendPath(Settings.ClientPath);
        }
        return _vhPath;
    }

    /// <summary>Combines what VirtualHere and USB/IP reported into <see cref="State"/>.</summary>
    private void Compose()
    {
        var s = new UsbState();
        if (_vh != null)
        {
            s.Servers.AddRange(_vh.Servers);
            s.AutoFind = _vh.AutoFind; s.AutoUseAll = _vh.AutoUseAll;
            s.ReverseLookup = _vh.ReverseLookup; s.ReverseSslLookup = _vh.ReverseSslLookup; s.RunningAsService = _vh.RunningAsService;
        }
        s.Servers.AddRange(Demo ? _demoIp : IpMonitor.Servers);
        State = s;
    }

    private void Publish()
    {
        Compose();
        var sig = Signature(State, Error);
        if (sig != _signature) { _signature = sig; Changed?.Invoke(); }
    }

    public event Action? Changed;
    public event Action? LocalUsbSettingChanged;        // the "show local USB in Device Manager" option was switched
    public event Action? LocalChanged;                  // the local USB tree was re-read and differs from before

    /// <summary>What changed since the app started (servers, hubs, devices). Not kept across restarts.</summary>
    public readonly DeviceLog DeviceLog = new();

    /// <summary>The PC's own USB root hubs (with everything below them). Empty unless the local view is switched on.</summary>
    public IReadOnlyList<LocalUsbNode> LocalRoots { get; private set; } = Array.Empty<LocalUsbNode>();
    public event Action<string, string, bool>? Notify;      // title, text, isError

    private readonly Timer _timer = new() { Interval = 2000 };
    private string _signature = "";
    private bool _refreshing;
    private bool _launching;

    /// <summary>Switches the optional "Local PC" branch of the Device Manager on or off and remembers the choice.</summary>
    public Task SetShowLocalUsbAsync(bool show)
    {
        Settings.ShowLocalUsb = show;
        if (!Demo) Settings.Save();
        if (show) StartLocal(); else StopLocal();
        LocalUsbSettingChanged?.Invoke();
        return Task.CompletedTask;
    }

    // ---- the local USB tree: read, watched and logged here so the log also fills while the window is closed --------

    private readonly SynchronizationContext _sync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    private LocalUsb.Watcher? _localWatcher;
    private bool _localKnown, _localRefreshing, _localAgain;
    private string _localSig = "";

    private void StartLocal()
    {
        _localKnown = false;
        _localSig = "";
        if (_localWatcher == null)
        {
            _localWatcher = new LocalUsb.Watcher();
            _localWatcher.Changed += () => _sync.Post(_ => _ = RefreshLocalAsync(), null);     // raised on a pool thread
        }
        _ = RefreshLocalAsync();
    }

    private void StopLocal()
    {
        _localWatcher?.Dispose();
        _localWatcher = null;
        LocalRoots = Array.Empty<LocalUsbNode>();
        _localKnown = false;
        _localSig = "";
    }

    /// <summary>Reads the local USB tree on a worker thread; logs and announces it only if it differs from what is known.</summary>
    public async Task RefreshLocalAsync()
    {
        if (!Settings.ShowLocalUsb) return;
        if (_localRefreshing) { _localAgain = true; return; }
        _localRefreshing = true;
        try
        {
            do
            {
                _localAgain = false;
                var scan = await Task.Run(LocalUsb.Scan);
                if (!Settings.ShowLocalUsb) return;
                var sig = LocalSignature(scan);
                if (sig == _localSig) continue;
                DeviceLog.NoteLocal(_localKnown ? LocalRoots : null, scan);
                _localKnown = true;
                _localSig = sig;
                LocalRoots = scan;
                LocalChanged?.Invoke();
            } while (_localAgain);
        }
        finally { _localRefreshing = false; }
    }

    private static string LocalSignature(IEnumerable<LocalUsbNode> nodes) =>
        string.Concat(nodes.Select(n => $"({n.InstanceId}|{n.Title}|{LocalSignature(n.Children)})"));

    /// <summary>Set by --demo: show made-up data and never touch a real VirtualHere client.</summary>
    public static bool Demo;

    public void Start()
    {
        if (Demo)
        {
            _vh = VhClient.ParseState(DemoData.Xml());
            _vh.AutoFind = true;
            _demoIp = DemoData.UsbIpServers();
            Settings.UsbIpServers.Clear(); Settings.UsbIpNames.Clear(); Settings.UsbIpDevices.Clear(); Settings.UsbIpAutoUse.Clear(); Settings.ManagerWindow = null;       // demo shows made-up data only, never your own servers or window
            Settings.UsbIpServers.Add(new UsbIpServerConfig { Host = "192.168.1.121", Name = "garage-pi" });    // in memory: demo never saves
            DeviceLog.NoteVh(_vh);
            DeviceLog.NoteUsbIp(_demoIp);
            if (Settings.ShowLocalUsb) StartLocal();
            Compose();
            Changed?.Invoke();
            return;
        }
        if (Settings.ShowLocalUsb) StartLocal();
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _ = StartupAsync();
    }

    private async Task StartupAsync()
    {
        // The VirtualHere client is only started if there is one on this PC; without it the app just does USB/IP.
        if (!VhClient.IsBackendRunning() && Settings.AutoStartClient && VhInstalled) await LaunchBackendAsync();
        await RefreshAsync();
    }

    public void Stop() { _timer.Stop(); _localWatcher?.Dispose(); _localWatcher = null; }

    // ---- state polling -------------------------------------------------------------------

    /// <summary>Refreshes both kinds of servers (each at its own pace, neither waits for the other).</summary>
    public Task RefreshAsync() => Demo ? Task.CompletedTask : Task.WhenAll(RefreshVhAsync(), RefreshUsbIpAsync());

    private async Task RefreshVhAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            UsbState? st = null; string? err = null;
            if (VhClient.IsBackendRunning())
            {
                try { st = await Client.GetStateAsync(); }
                catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or System.Xml.XmlException)
                {
                    Log(ex);
                    err = _launching ? "Starting VirtualHere client…" : "VirtualHere client is not running";
                }
            }
            else if (_launching) err = "Starting VirtualHere client…";
            else if (VhInstalled) err = "VirtualHere client is not running";
            // else: there is no VirtualHere client on this PC, which is fine and nothing to report

            _vh = st; Error = err;
            DeviceLog.NoteVh(st);
            Watchdog(st != null);
            Publish();
        }
        finally { _refreshing = false; }
    }

    /// <summary>Asks the USB/IP servers for their devices and the USB/IP client for what is attached.</summary>
    public async Task RefreshUsbIpAsync(bool force = false)
    {
        if (Demo) return;
        try { await IpMonitor.RefreshAsync(force); }
        catch (Exception ex) { Log(ex); return; }
        if (!IpMonitor.Ready) return;
        DeviceLog.NoteUsbIp(IpMonitor.Servers);
        Publish();
        await AutoUseUsbIpAsync();
    }

    // ---- keeping the client alive --------------------------------------------------------

    private const int MaxRestartAttempts = 5;
    private bool _suppressRestart;      // the user shut the client down on purpose
    private bool _wasUp;
    private int _restartAttempts;
    private DateTime _nextRestart = DateTime.MinValue;

    /// <summary>Restarts a client that disappeared (crash, killed), backing off 5 s, 10 s, 20 s… up to 5 tries.</summary>
    private void Watchdog(bool up)
    {
        if (up)
        {
            if (!_wasUp && _restartAttempts > 0) Notify?.Invoke("VirtualHere", "The VirtualHere client had stopped and was restarted.", false);
            if (!_wasUp) _suppressRestart = false;     // only a fresh start clears it, not the poll that precedes the exit
            _wasUp = true; _restartAttempts = 0;
            return;
        }
        _wasUp = false;
        if (_launching || _suppressRestart || !Settings.AutoStartClient || !VhInstalled) return;
        if (_restartAttempts >= MaxRestartAttempts || DateTime.UtcNow < _nextRestart) return;
        _restartAttempts++;
        _nextRestart = DateTime.UtcNow.AddSeconds(Math.Min(300, 5 * Math.Pow(2, _restartAttempts - 1)));
        _ = RestartAsync();
    }

    private async Task RestartAsync()
    {
        await LaunchBackendAsync();
        if (!VhClient.IsBackendRunning() && _restartAttempts >= MaxRestartAttempts)
            Notify?.Invoke("VirtualHere", "The VirtualHere client stopped and could not be restarted. Use \"Start VirtualHere client\" in the tray menu.", true);
    }

    /// <summary>User-initiated start: clears any "shut down on purpose" state and the retry budget.</summary>
    public async Task StartClientAsync()
    {
        _suppressRestart = false; _restartAttempts = 0; _nextRestart = DateTime.MinValue;
        await LaunchBackendAsync();
        await RefreshAsync();
    }

    /// <summary>User-initiated shut down: the watchdog must not bring the client back.</summary>
    public async Task ShutdownClientAsync()
    {
        _suppressRestart = true;
        await RunAsync(x => x.ExitAsync());
    }

    /// <summary>Diagnostics for rare events (DPI changes). Appends to dpi.log, trimmed past 200 KB.</summary>
    internal static void LogInfo(string message)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "USBWinTray");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "dpi.log");
            if (File.Exists(file) && new FileInfo(file).Length > 200_000) File.Delete(file);
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch { }
    }

    internal static void Log(Exception ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "USBWinTray");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "last-error.txt"), DateTime.Now + "\n" + ex);
        }
        catch { }
    }

    private string Signature(UsbState s, string? err)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(err).Append(VhOnline).Append(IpMonitor.ExePath != null);
        sb.Append(s.AutoFind).Append(s.AutoUseAll).Append(s.ReverseLookup).Append(s.ReverseSslLookup);
        foreach (var srv in s.Servers)
        {
            sb.Append('|').Append(srv.Kind).Append(srv.Serial).Append(srv.Name).Append(srv.ConnectionState).Append(srv.Error).Append(srv.ErrorText);
            foreach (var d in srv.Devices)
                sb.Append(';').Append(d.Address).Append(d.DisplayName).Append((int)d.State).Append(d.HolderText).Append(d.AutoUse).Append(d.ComPort).Append(d.HubPort);
        }
        return sb.ToString();
    }

    // ---- actions -------------------------------------------------------------------------

    /// <summary>Runs a command, reports anything other than "OK" to the user, then refreshes immediately.</summary>
    public async Task<string> RunAsync(Func<VhClient, Task<string>> action, string? failTitle = null)
    {
        string result;
        try { result = (await action(Client)).Trim(); }
        catch (Exception ex) { result = "ERROR: " + ex.Message; }
        if (failTitle != null && !result.Equals("OK", StringComparison.OrdinalIgnoreCase) && result.Length > 0)
            Notify?.Invoke(failTitle, result, true);
        await RefreshAsync();
        return result;
    }

    public Task ToggleDeviceAsync(UsbDevice d)
    {
        if (Demo)       // in demo mode a click just flips the device between free and used
        {
            var node = "d:" + d.Address;
            if (d.State == DeviceState.Available) { d.State = DeviceState.InUseByMe; DeviceLog.Add($"\"{d.DisplayName}\" is now used by you", node); }
            else if (d.State == DeviceState.InUseByMe) { d.State = DeviceState.Available; DeviceLog.Add($"\"{d.DisplayName}\" was released", node); }
            Changed?.Invoke();
            return Task.CompletedTask;
        }
        if (d.IsUsbIp) return ToggleUsbIpAsync(d);
        switch (d.State)
        {
            case DeviceState.InUseByMe:
            case DeviceState.Connecting:
                return RunAsync(c => c.StopUsingAsync(d.ReleaseAddress), "Could not stop using " + d.DisplayName);
            case DeviceState.InUseByOther:
                Notify?.Invoke(d.DisplayName, d.InUseByText + ". Use \"Disconnect from user…\" in the device menu to take it over.", true);
                return Task.CompletedTask;
            default:
                return RunAsync(c => c.UseAsync(d.Address), "Could not use " + d.DisplayName);
        }
    }

    /// <summary>Forces a device held by another client to be released, then re-reads the state to see whether it worked.</summary>
    public async Task DisconnectUserAsync(UsbDevice d)
    {
        var holder = d.HolderText.Length > 0 ? d.HolderText : "another client";
        if (Dialogs.Message($"\"{d.DisplayName}\" is in use by {holder}.\n\nDisconnect it from that user? Whatever they are doing with the device is interrupted.",
                "VirtualHere", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var r = await RunAsync(c => c.DisconnectUserAsync(d.Address));
        var now = State?.AllDevices.FirstOrDefault(x => x.Address == d.Address);
        if (now is { State: DeviceState.InUseByOther })
            Notify?.Invoke("Could not disconnect " + d.DisplayName, string.IsNullOrWhiteSpace(r) || r == "OK" ? "The server kept the device with " + holder + "." : r, true);
    }

    /// <summary>Uses every free device on a server, one after the other, and reports the ones that failed.</summary>
    public async Task UseAllAsync(UsbServer shown)
    {
        var s = Latest(shown);          // the menu may have been built from an older state
        var failed = new List<string>();
        foreach (var d in s.Devices.Where(d => d.State == DeviceState.Available).ToList())
        {
            string r;
            try
            {
                r = s.IsUsbIp ? await IpMonitor.AttachAsync(s, d) : (await Client.UseAsync(d.Address)).Trim();
                if (s.IsUsbIp && r.Length == 0) r = "OK";
            }
            catch (Exception ex) { r = "ERROR: " + ex.Message; }
            if (!r.Equals("OK", StringComparison.OrdinalIgnoreCase)) failed.Add($"{d.DisplayName}: {r}");
        }
        if (failed.Count > 0) Notify?.Invoke("Could not use all devices on " + s.Name, string.Join("\n", failed), true);
        await RefreshAsync();
        if (s.IsUsbIp) await RefreshUsbIpAsync(force: true);
    }

    /// <summary>Stops using every device in use on a server, or on all servers if none is given.</summary>
    public async Task StopUsingAllAsync(UsbServer? server = null)
    {
        var servers = server != null ? new[] { Latest(server) } : State.Servers.ToArray();
        var failed = new List<string>();
        foreach (var s in servers)
            foreach (var d in s.Devices.Where(d => d.InUseByMe).ToList())
            {
                try
                {
                    if (!s.IsUsbIp) await Client.StopUsingAsync(d.ReleaseAddress);
                    else if (await IpMonitor.DetachAsync(d) is { Length: > 0 } error) failed.Add($"{d.DisplayName}: {error}");
                }
                catch (Exception ex) { failed.Add($"{d.DisplayName}: {ex.Message}"); }
            }
        if (failed.Count > 0) Notify?.Invoke("Could not stop using all devices", string.Join("\n", failed), true);
        await RefreshAsync();
        await RefreshUsbIpAsync(force: true);
    }

    // Menus and tree nodes hold the objects of the state they were built from, and every refresh makes new ones. So servers and
    // devices are matched by what identifies them, never by reference, and actions act on the current state.
    public UsbServer? ServerOf(UsbDevice d) => State.Servers.FirstOrDefault(s => s.Devices.Any(x => ReferenceEquals(x, d) || x.Address == d.Address));

    private UsbServer Latest(UsbServer s) => State.Servers.FirstOrDefault(x => x.Serial == s.Serial) ?? s;

    // ---- USB/IP ----------------------------------------------------------------------------------------------------------

    private async Task ToggleUsbIpAsync(UsbDevice d)
    {
        var server = ServerOf(d);
        var current = server?.Devices.FirstOrDefault(x => x.Address == d.Address);
        if (server == null || current == null)
        {
            Notify?.Invoke("Could not use " + d.DisplayName, "The server is not listed any more (it may have stopped answering).", true);
            return;
        }
        d = current;
        bool detach = d.State == DeviceState.InUseByMe;
        string error;
        try { error = detach ? await IpMonitor.DetachAsync(d) : await IpMonitor.AttachAsync(server, d); }
        catch (Exception ex) { error = ex.Message; }
        if (error.Length > 0) Notify?.Invoke((detach ? "Could not stop using " : "Could not use ") + d.DisplayName, error, true);
        await RefreshUsbIpAsync(force: true);
    }

    /// <summary>Adds a USB/IP server to the list (false if it is already there).</summary>
    public async Task<bool> AddUsbIpServerAsync(string host, int port)
    {
        if (Settings.UsbIpServers.Any(c => c.Key == UsbIp.Key(host, port))) return false;
        Settings.UsbIpServers.Add(new UsbIpServerConfig { Host = host, Port = port });
        Settings.Save();
        await RefreshUsbIpAsync(force: true);
        return true;
    }

    public async Task RemoveUsbIpServerAsync(string key)
    {
        Settings.UsbIpServers.RemoveAll(c => c.Key == key);
        Settings.Save();
        await RefreshUsbIpAsync(force: true);
    }

    public async Task RemoveAllUsbIpServersAsync()
    {
        Settings.UsbIpServers.Clear();
        Settings.Save();
        await RefreshUsbIpAsync(force: true);
    }

    public async Task RenameUsbIpServerAsync(UsbServer server, string name)
    {
        var cfg = Settings.UsbIpServers.FirstOrDefault(c => c.Key == server.Serial);
        if (cfg == null) return;
        cfg.Name = name.Trim() == cfg.Host ? "" : name.Trim();
        Settings.Save();
        await RefreshUsbIpAsync(force: true);
    }

    /// <summary>Gives a USB/IP device a nickname (empty text removes it); USB/IP itself only knows vendor and product ids.</summary>
    public async Task RenameUsbIpDeviceAsync(UsbServer server, UsbDevice device, string nickname)
    {
        var key = server.Serial + "/" + device.BusId;
        if (string.IsNullOrWhiteSpace(nickname)) Settings.UsbIpNames.Remove(key); else Settings.UsbIpNames[key] = nickname.Trim();
        Settings.Save();
        await RefreshUsbIpAsync(force: true);
    }

    // ---- auto-use for USB/IP devices (VirtualHere does this itself; USB/IP does not) -------------------------------------------

    private readonly HashSet<string> _autoTried = new();     // devices already tried since they appeared: a manual detach is not undone
    private bool _autoBusy;

    /// <summary>Switches one kind of auto-use ("device", "devicePort", "port") on or off for a USB/IP device.</summary>
    public async Task ToggleUsbIpAutoUseAsync(UsbDevice shown, string mode)
    {
        var server = ServerOf(shown);
        var d = server?.Devices.FirstOrDefault(x => x.Address == shown.Address) ?? shown;
        if (Demo)
        {
            var modes = d.AutoUse.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(m => m != "not-set").ToList();
            if (!modes.Remove(mode)) modes.Add(mode);
            d.AutoUse = modes.Count == 0 ? "not-set" : string.Join(",", UsbIpAutoUse.Modes.Where(modes.Contains));
            Changed?.Invoke();
            return;
        }
        if (server == null) return;
        if (Settings.UsbIpAutoUse.RemoveAll(r => r.Mode == mode && UsbIpAutoUse.Matches(r, server.Serial, d)) == 0)
        {
            Settings.UsbIpAutoUse.Add(UsbIpAutoUse.Create(mode, server.Serial, d));
            _autoTried.Remove(d.Address);               // switching it on attaches the device now if it is free
        }
        Settings.Save();
        await RefreshUsbIpAsync(force: true);
    }

    /// <summary>Attaches every free USB/IP device that has an auto-use setting, once each time it shows up.</summary>
    private async Task AutoUseUsbIpAsync()
    {
        if (_autoBusy || Demo) return;
        _autoBusy = true;
        try
        {
            var servers = IpMonitor.Servers;
            var present = servers.SelectMany(s => s.Devices.Select(d => d.Address)).ToHashSet();
            _autoTried.RemoveWhere(a => !present.Contains(a));      // unplugged, or its server went away: try again when it is back
            if (IpMonitor.ExePath == null) return;
            bool any = false;
            foreach (var s in servers.Where(s => s.Connected))
                foreach (var d in s.Devices.Where(d => d.State == DeviceState.Available && d.AutoUseEnabled).ToList())
                {
                    if (!_autoTried.Add(d.Address)) continue;
                    any = true;
                    string error;
                    try { error = await IpMonitor.AttachAsync(s, d); }
                    catch (Exception ex) { error = ex.Message; }
                    if (error.Length > 0) Notify?.Invoke("Could not auto-use " + d.DisplayName, error, true);
                }
            if (any) await RefreshUsbIpAsync(force: true);
        }
        finally { _autoBusy = false; }
    }

    /// <summary>True if "Forget device" would change anything for this device.</summary>
    public static bool CanRemove(UsbDevice d) =>
        d.State is DeviceState.InUseByMe or DeviceState.Connecting || !string.IsNullOrWhiteSpace(d.Nickname)
        || (d.IsUsbIp ? d.NameFromDevice || d.AutoUseEnabled : d.AutoUse is "device" or "devicePort" or "port");

    /// <summary>
    /// Forgets a device: stops using it, clears its auto-use settings and removes the names given to it (and, for USB/IP, the
    /// name and serial number remembered from the device, which are read again the next time it is attached).
    /// </summary>
    public async Task RemoveDeviceAsync(UsbDevice shown)
    {
        var server = ServerOf(shown);
        var d = server?.Devices.FirstOrDefault(x => x.Address == shown.Address) ?? shown;
        var problems = new List<string>();

        if (Demo)
        {
            d.State = DeviceState.Available; d.Nickname = ""; d.AutoUse = "not-set";
            Changed?.Invoke();
            return;
        }

        if (d.IsUsbIp)
        {
            // the auto-use settings go first, or a refresh between the detach and their removal would attach the device again
            if (server != null) { Settings.UsbIpAutoUse.RemoveAll(r => UsbIpAutoUse.Matches(r, server.Serial, d)); _autoTried.Remove(d.Address); }
            if (d.InUseByMe && await IpMonitor.DetachAsync(d) is { Length: > 0 } error) problems.Add(error);
            if (server != null)
            {
                Settings.UsbIpNames.Remove(server.Serial + "/" + d.BusId);
                IpMonitor.Forget(server.Serial, d.BusId);
                Settings.Save();
            }
            if (problems.Count > 0) Notify?.Invoke("Could not stop using " + d.DisplayName, string.Join("\n", problems), true);
            await RefreshUsbIpAsync(force: true);
            return;
        }

        if (d.State is DeviceState.InUseByMe or DeviceState.Connecting)
            await RunAsync(c => c.StopUsingAsync(d.ReleaseAddress), "Could not stop using " + d.DisplayName);

        // VirtualHere only toggles auto-use settings, so switch off whichever one the device reports, then look again (it can have several)
        for (int i = 0; i < 3; i++)
        {
            var now = State.AllDevices.FirstOrDefault(x => x.Address == d.Address);
            Func<VhClient, Task<string>>? off = now?.AutoUse switch
            {
                "device" => c => c.AutoUseDeviceAsync(d.Address),
                "devicePort" => c => c.AutoUseDevicePortAsync(d.Address),
                "port" => c => c.AutoUsePortAsync(d.Address),
                _ => null,
            };
            if (off == null) break;
            await RunAsync(off, "Could not clear auto-use");
        }

        if (!string.IsNullOrWhiteSpace(d.Nickname)) await RunAsync(c => c.RenameDeviceAsync(d.Address, ""), "Could not remove the name");
    }

    public void SetUsbIpPath(string path)
    {
        Settings.UsbIpPath = path;
        Settings.Save();
        _ = RefreshUsbIpAsync(force: true);
    }

    // ---- the real VirtualHere client process ---------------------------------------------

    public string? ClientPath => VhClient.FindBackendPath(Settings.ClientPath);

    /// <summary>
    /// Starts the original client on a private, never-displayed desktop. Its main window, tray icon and
    /// any dialogs are created there, so none of them ever reach the user's screen, while the IPC pipe
    /// (which isn't tied to a desktop) keeps working. The client keeps running if this app exits.
    /// </summary>
    public async Task LaunchBackendAsync(bool visible = false)
    {
        var path = ClientPath;
        if (path == null) { Error = "VirtualHere client not found"; Notify?.Invoke("VirtualHere", "Could not find vhui64.exe. Use Tools → Locate VirtualHere client… to tell the app where it is.", true); return; }
        _launching = true;
        try
        {
            if (visible || !Settings.HideClientWindow)
                Process.Start(new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = true });
            else
                StartOnHiddenDesktop(path);
            for (int i = 0; i < 50 && !VhClient.IsBackendRunning(); i++) await Task.Delay(200);
        }
        catch (Exception ex) { Notify?.Invoke("VirtualHere", "Failed to start client: " + ex.Message, true); }
        finally { _launching = false; }
    }

    private static void StartOnHiddenDesktop(string exe)
    {
        var desk = CreateDesktopW("USBWinTrayHidden", IntPtr.Zero, IntPtr.Zero, 0, 0x10000000 /* GENERIC_ALL */, IntPtr.Zero);
        if (desk == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        // The desktop handle is deliberately left open: it must outlive the client process.
        var si = new STARTUPINFO { lpDesktop = @"WinSta0\USBWinTrayHidden" };
        si.cb = Marshal.SizeOf(si);
        if (!CreateProcessW(null, "\"" + exe + "\"", IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero,
                Path.GetDirectoryName(exe), ref si, out var pi))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
    }

    /// <summary>Shows the original window; if the client runs on the hidden desktop, offers to restart it visibly.</summary>
    public async Task ShowOriginalClientAsync()
    {
        var path = ClientPath;
        var procs = path == null ? Array.Empty<Process>() : Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
        int shown = 0;
        foreach (var p in procs) shown += ShowWindowsOf(p.Id);
        if (shown > 0) return;
        if (procs.Length > 0 && Dialogs.Message(
                "The VirtualHere client is running on a hidden desktop, so its window can't be shown.\n\n" +
                "Restart it with a visible window? This disconnects all devices you are using.",
                "VirtualHere", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        if (procs.Length > 0)
        {
            _suppressRestart = true;      // we relaunch it ourselves, visibly
            try { await Client.ExitAsync(); } catch { }
            for (int i = 0; i < 50 && VhClient.IsBackendRunning(); i++) await Task.Delay(100);
        }
        await LaunchBackendAsync(visible: true);
    }

    // ---- Win32 helpers -------------------------------------------------------------------

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr devmode, int flags, uint access, IntPtr sa);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
        IntPtr env, string? dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    private static int ShowWindowsOf(int pid)
    {
        int n = 0;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var p);
            if (p == pid && GetWindowTextLength(h) > 0) { ShowWindow(h, 9); SetForegroundWindow(h); n++; }
            return true;
        }, IntPtr.Zero);
        return n;
    }

    // ---- start with Windows --------------------------------------------------------------

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static bool StartWithWindows
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("USBWinTray") != null; }
        set
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k == null) return;
            if (value) k.SetValue("USBWinTray", "\"" + Environment.ProcessPath + "\"");
            else k.DeleteValue("USBWinTray", false);
        }
    }
}
