using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace USBWinTray;

public enum LocalKind { RootHub, Hub, Device }

/// <summary>One node of the PC's own USB tree: a root hub, an external hub, or a device.</summary>
public sealed class LocalUsbNode
{
    public string InstanceId = "";          // e.g. USB\VID_046D&PID_085E\3A781DBC
    public string Name = "";                // what the device reports ("Logitech BRIO"), else the driver's description
    public LocalKind Kind;
    public int Vid, Pid;
    public string Serial = "";
    public uint Port;
    public string Class = "";               // setup class (USB, Net, Camera, ...)
    public string Service = "";             // driver service (USBHUB3, usbccgp, ...)
    public uint Problem;                    // Windows' problem code, 0 = fine
    public string Interfaces = "";          // classes of the interfaces/children (HIDClass, Image, DiskDrive, ...)
    public string ComPort = "";             // COMn when the device provides a serial port
    public string Controller = "";          // root hubs: the host controller they belong to
    public string HardwareId = "";
    public LocalUsbNode? Parent;
    public List<LocalUsbNode> Children = new();

    public string VidPid => Vid == 0 && Pid == 0 ? "" : $"{Vid:X4}:{Pid:X4}";

    /// <summary>Text of the tree node.</summary>
    public string Title => Name + (ComPort.Length > 0 ? $" ({ComPort})" : "") + (Problem != 0 ? " – problem" : "");
}

/// <summary>
/// The PC's own USB hubs and devices, read through the Windows device tree (CfgMgr32): no administrator rights, no extra
/// packages, ~25 ms for a full walk. Devices attached through VirtualHere or USB/IP show up under a virtual host
/// controller; that controller is skipped, those devices are already listed under their server.
/// </summary>
public static class LocalUsb
{
    // ---- scanning ------------------------------------------------------------------------------------------------

    public static List<LocalUsbNode> Scan()
    {
        if (Controller.Demo) return DemoTree();
        var roots = new List<LocalUsbNode>();
        try
        {
            Cm.CM_Get_Device_ID_List_SizeW(out var len, "USB", 0x1 /*FILTER_ENUMERATOR*/ | 0x100 /*FILTER_PRESENT*/);
            var buf = new char[len];
            Cm.CM_Get_Device_ID_ListW("USB", buf, len, 0x1 | 0x100);
            foreach (var id in new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)) continue;
                if (Cm.CM_Locate_DevNodeW(out var hub, id, 0) != 0) continue;
                Cm.CM_Get_Parent(out var hc, hub, 0);
                var hcDesc = Cm.Prop(hc, Cm.DESC);
                var hcId = Cm.Id(hc);
                if (hcDesc.Contains("VirtualHere", StringComparison.OrdinalIgnoreCase) || hcId.StartsWith(@"ROOT\USB", StringComparison.OrdinalIgnoreCase))
                    continue;                                               // the virtual controllers of VirtualHere and USB/IP
                // "PCI bus 0, device 20, function 0" -> "PCI 0:20.0": the long controller name goes into the info dialog
                var loc = Regex.Match(Cm.Prop(hc, Cm.LOCATION), @"bus (\d+), device (\d+), function (\d+)");
                var short_ = loc.Success ? $" [PCI {loc.Groups[1].Value}:{loc.Groups[2].Value}.{loc.Groups[3].Value}]" : "";
                var node = new LocalUsbNode
                {
                    InstanceId = id, Kind = LocalKind.RootHub, Class = "USB", Service = Cm.Prop(hub, Cm.SERVICE),
                    Name = Clean(Cm.Prop(hub, Cm.DESC)) + short_,
                    Controller = Clean(hcDesc) + (Cm.Prop(hc, Cm.LOCATION).Length > 0 ? $" ({Cm.Prop(hc, Cm.LOCATION)})" : ""),
                };
                Walk(hub, node);
                roots.Add(node);
            }
        }
        catch (Exception ex) { Controller.Log(ex); }
        return roots;
    }

    private static void Walk(uint dn, LocalUsbNode parent)
    {
        foreach (var c in Cm.Children(dn))
        {
            var id = Cm.Id(c);
            if (!id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)) continue;   // HID, disks, ... below are this device's own interfaces
            if (id.Contains("&MI_", StringComparison.OrdinalIgnoreCase)) continue;         // interface of a composite device
            Cm.CM_Get_DevNode_Status(out _, out var problem, c, 0);

            var name = Cm.PropStr(c, Cm.BusReportedDesc);                                 // the product string the device reports
            if (name.Length == 0) name = Cm.Prop(c, Cm.FRIENDLY);
            if (name.Length == 0) name = Cm.Prop(c, Cm.DESC);

            var seg = id.Split('\\');                                                      // USB \ VID_xxxx&PID_xxxx \ serial-or-location
            var (vid, pid) = ParseVidPid(seg.Length > 1 ? seg[1] : "");
            var service = Cm.Prop(c, Cm.SERVICE);
            var (classes, com) = Describe(c);
            var node = new LocalUsbNode
            {
                InstanceId = id, Name = Clean(name), Vid = vid, Pid = pid,
                Serial = seg.Length > 2 && !seg[2].Contains('&') ? seg[2] : "",
                Port = Cm.PropUInt(c, Cm.Address), Class = Cm.Prop(c, Cm.CLASS), Service = service, Problem = problem,
                Interfaces = classes, ComPort = com, HardwareId = Cm.Prop(c, Cm.HARDWAREID), Parent = parent,
                Kind = service.StartsWith("USBHUB", StringComparison.OrdinalIgnoreCase) ? LocalKind.Hub : LocalKind.Device,
            };
            parent.Children.Add(node);
            Walk(c, node);
        }
    }

    /// <summary>Classes of everything below a device (interfaces, disks, HID...) and the COM port it provides, if any.</summary>
    private static (string classes, string com) Describe(uint dn)
    {
        var classes = new SortedSet<string>();
        var ports = new List<string>();      // a device can provide several (an ST-Link has two virtual COM ports)
        void Visit(uint n, int depth)
        {
            foreach (var c in Cm.Children(n))
            {
                var id = Cm.Id(c);
                var isInterface = id.Contains("&MI_", StringComparison.OrdinalIgnoreCase);
                if (id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) && !isInterface) continue;   // a hub's child device, not ours
                var cls = Cm.Prop(c, Cm.CLASS);
                if (cls.Length > 0 && !cls.Equals("USB", StringComparison.OrdinalIgnoreCase)) classes.Add(cls);
                var m = Regex.Match(Cm.Prop(c, Cm.FRIENDLY), @"\((COM\d+)\)");
                if (m.Success && !ports.Contains(m.Groups[1].Value)) ports.Add(m.Groups[1].Value);
                if (depth < 3) Visit(c, depth + 1);
            }
        }
        Visit(dn, 0);
        // in numeric order, "COM24, COM25"
        return (string.Join(", ", classes), string.Join(", ", ports.OrderBy(p => int.Parse(p[3..]))));
    }

    /// <summary>The COM ports a device (given as a device node) provides, e.g. "COM24, COM25", or an empty string.</summary>
    internal static string ComPortOf(uint devNode) => Describe(devNode).com;

    private static (int vid, int pid) ParseVidPid(string s)
    {
        var m = Regex.Match(s, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
        return m.Success ? (Convert.ToInt32(m.Groups[1].Value, 16), Convert.ToInt32(m.Groups[2].Value, 16)) : (0, 0);
    }

    private static string Clean(string s) => Regex.Replace(s.Trim(), @"\s{2,}", " ");

    /// <summary>All devices at and below the given nodes, in tree order. Hubs (root hubs included) are not devices here.</summary>
    public static IEnumerable<LocalUsbNode> DevicesBelow(IEnumerable<LocalUsbNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (n.Kind == LocalKind.Device) yield return n;
            foreach (var d in DevicesBelow(n.Children)) yield return d;
        }
    }

    // ---- actions -------------------------------------------------------------------------------------------------

    /// <summary>Windows' own Properties dialog for the device (works without elevation).</summary>
    public static void ShowProperties(string instanceId)
    {
        if (Controller.Demo) return;
        Process.Start(new ProcessStartInfo("rundll32.exe", $"devmgr.dll,DeviceProperties_RunDLL /DeviceID \"{instanceId}\"") { UseShellExecute = false });
    }

    /// <summary>Asks Windows to eject ("Safely remove") the device. Returns an error text, or "" on success.</summary>
    public static string Eject(string instanceId)
    {
        if (Controller.Demo) return "";
        if (Cm.CM_Locate_DevNodeW(out var dn, instanceId, 0) != 0) return "The device is no longer connected.";
        var veto = new StringBuilder(260);
        int r = Cm.CM_Request_Device_EjectW(dn, out int vetoType, veto, 260, 0);
        if (r == 0) return "";
        return veto.Length > 0 ? $"Windows refused: {veto}" : $"Windows could not remove the device (code {r}, veto {vetoType}). It may be in use, or not removable.";
    }

    /// <summary>Multi-line device information in the style of the VirtualHere "device info" dialog.</summary>
    public static string InfoText(LocalUsbNode n)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"NAME: {n.Name}");
        if (n.Kind != LocalKind.RootHub)
        {
            var vendor = VendorName(n.Vid);
            sb.AppendLine($"VENDOR: {(vendor.Length > 0 ? vendor : "(unknown)")}");
            sb.AppendLine($"VENDOR ID: 0x{n.Vid:x4}");
            sb.AppendLine($"PRODUCT ID: 0x{n.Pid:x4}");
            if (n.Serial.Length > 0) sb.AppendLine($"SERIAL: {n.Serial}");
            sb.AppendLine($"TYPE: {(n.Kind == LocalKind.Hub ? "Hub" : "Device")}");
            if (n.Interfaces.Length > 0) sb.AppendLine($"INTERFACES: {n.Interfaces}");
            if (n.ComPort.Length > 0) sb.AppendLine($"{(n.ComPort.Contains(',') ? "COM PORTS" : "COM PORT")}: {n.ComPort}");
            sb.AppendLine($"PORT: {n.Port}" + (n.Parent != null ? $" on {n.Parent.Name}" : ""));
        }
        else sb.AppendLine($"CONTROLLER: {n.Controller}");
        sb.AppendLine($"DRIVER: {(n.Service.Length > 0 ? n.Service : "-")}");
        sb.AppendLine($"STATUS: {(n.Problem == 0 ? "OK" : $"problem code {n.Problem}")}");
        sb.AppendLine($"INSTANCE ID: {n.InstanceId}");
        if (n.HardwareId.Length > 0) sb.AppendLine($"HARDWARE ID: {n.HardwareId}");
        return sb.ToString();
    }

    private static readonly Dictionary<int, string> Vendors = new()
    {
        [0x03EB] = "Atmel", [0x03F0] = "HP", [0x0403] = "FTDI", [0x045E] = "Microsoft", [0x046D] = "Logitech",
        [0x047F] = "Plantronics", [0x04B4] = "Cypress", [0x04D8] = "Microchip", [0x04D9] = "Holtek", [0x04E8] = "Samsung",
        [0x0451] = "Texas Instruments", [0x0483] = "STMicroelectronics", [0x05AC] = "Apple", [0x05E3] = "Genesys Logic",
        [0x067B] = "Prolific", [0x0781] = "SanDisk", [0x08BB] = "Texas Instruments (audio)", [0x0951] = "Kingston",
        [0x0A5C] = "Broadcom", [0x0B0E] = "GN Audio (Jabra)", [0x0BC2] = "Seagate", [0x0BDA] = "Realtek", [0x0C72] = "PEAK-System",
        [0x0D8C] = "C-Media", [0x0FD9] = "Elgato", [0x1038] = "SteelSeries", [0x1050] = "Yubico", [0x1058] = "Western Digital",
        [0x10C4] = "Silicon Labs", [0x1235] = "Focusrite", [0x1395] = "Sennheiser", [0x1462] = "MSI", [0x1532] = "Razer",
        [0x174C] = "ASMedia", [0x17EF] = "Lenovo", [0x1915] = "Nordic Semiconductor", [0x1A86] = "QinHeng (WCH)", [0x1B1C] = "Corsair",
        [0x1D6B] = "Linux Foundation", [0x1FC9] = "NXP", [0x2109] = "VIA Labs", [0x2341] = "Arduino", [0x2B7E] = "Xiaomi (camera)",
        [0x27C6] = "Goodix", [0x2E8A] = "Raspberry Pi", [0x303A] = "Espressif", [0x413C] = "Dell", [0x8086] = "Intel", [0x8087] = "Intel",
    };

    public static string VendorName(int vid) => Vendors.TryGetValue(vid, out var v) ? v : "";

    // ---- made-up tree for --demo ---------------------------------------------------------------------------------

    private static List<LocalUsbNode> DemoTree()
    {
        LocalUsbNode N(LocalKind k, string name, int vid, int pid, uint port, string iface, LocalUsbNode parent, string com = "", string serial = "", string cls = "USB")
        {
            var n = new LocalUsbNode
            {
                InstanceId = $@"USB\VID_{vid:X4}&PID_{pid:X4}\{(serial.Length > 0 ? serial : "5&1A2B3C4D&0&" + port)}", Name = name, Kind = k, Vid = vid, Pid = pid,
                Port = port, Interfaces = iface, ComPort = com, Serial = serial, Class = cls, Parent = parent,
                Service = k == LocalKind.Hub ? "USBHUB3" : "usbccgp", HardwareId = $@"USB\VID_{vid:X4}&PID_{pid:X4}",
            };
            parent.Children.Add(n);
            return n;
        }
        var root1 = new LocalUsbNode { InstanceId = @"USB\ROOT_HUB30\4&2ECBCF56&0&0", Kind = LocalKind.RootHub, Name = "USB Root Hub (USB 3.0) [PCI 0:20.0]", Controller = "USB xHCI Compliant Host Controller (PCI bus 0, device 20, function 0)", Class = "USB", Service = "USBHUB3" };
        var dock = N(LocalKind.Hub, "Docking station hub", 0x0BDA, 0x0487, 4, "", root1);
        N(LocalKind.Device, "USB Storage", 0x05E3, 0x0764, 2, "DiskDrive", dock, serial: "000000002961");
        N(LocalKind.Device, "Gigabit LAN", 0x0BDA, 0x8153, 4, "Net", dock, serial: "111000001");
        var hub2 = N(LocalKind.Hub, "Generic SuperSpeed USB Hub", 0x0451, 0x8140, 2, "", dock);
        N(LocalKind.Device, "HD Pro Webcam C920", 0x046D, 0x082D, 1, "Camera, HIDClass", hub2, serial: "A1B2C3D4");
        var root2 = new LocalUsbNode { InstanceId = @"USB\ROOT_HUB30\4&297D7E87&0&0", Kind = LocalKind.RootHub, Name = "USB Root Hub (USB 3.0) [PCI 0:13.0]", Controller = "USB xHCI Compliant Host Controller (PCI bus 0, device 13, function 0)", Class = "USB", Service = "USBHUB3" };
        N(LocalKind.Device, "Fingerprint Sensor", 0x27C6, 0x689A, 7, "", root2, cls: "Biometric");
        N(LocalKind.Device, "Intel(R) Wireless Bluetooth(R)", 0x8087, 0x0033, 10, "Bluetooth, Net", root2);
        N(LocalKind.Device, "USB Serial Adapter", 0x10C4, 0xEA60, 3, "Ports", root2, com: "COM4", serial: "0001");
        N(LocalKind.Device, "Wireless Keyboard Receiver", 0x046D, 0xC52B, 5, "HIDClass", root2);
        return new List<LocalUsbNode> { root1, root2 };
    }

    // ---- change notifications ------------------------------------------------------------------------------------

    /// <summary>
    /// Tells when USB devices or hubs arrive or leave (CM_Register_Notification, no window needed). <see cref="Changed"/> is
    /// raised on a thread-pool thread, debounced, so a docking station that adds ten devices at once reports once.
    /// </summary>
    public sealed class Watcher : IDisposable
    {
        public event Action? Changed;
        private readonly Cm.NotifyCallback _callback;          // kept alive: Windows calls it from native code
        private readonly List<IntPtr> _handles = new();
        private readonly System.Threading.Timer _debounce;

        public Watcher()
        {
            _debounce = new System.Threading.Timer(_ => Changed?.Invoke(), null, Timeout.Infinite, Timeout.Infinite);
            _callback = (_, _, _, _, _) => { _debounce.Change(500, Timeout.Infinite); return 0; };
            if (Controller.Demo) return;
            foreach (var guid in new[] { "A5DCBF10-6530-11D2-901F-00C04FB951ED" /*USB device*/, "F18A0E88-C30C-11D0-8815-00A0C906BED8" /*USB hub*/ })
            {
                var filter = Marshal.AllocHGlobal(416);               // CM_NOTIFY_FILTER: 16 byte header + 400 byte union
                try
                {
                    for (int i = 0; i < 416; i += 4) Marshal.WriteInt32(filter, i, 0);
                    Marshal.WriteInt32(filter, 0, 416);               // cbSize
                    Marshal.WriteInt32(filter, 8, 0);                 // CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE
                    Marshal.Copy(new Guid(guid).ToByteArray(), 0, filter + 16, 16);
                    if (Cm.CM_Register_Notification(filter, IntPtr.Zero, _callback, out var h) == 0) _handles.Add(h);
                }
                finally { Marshal.FreeHGlobal(filter); }
            }
        }

        public void Dispose()
        {
            foreach (var h in _handles) Cm.CM_Unregister_Notification(h);
            _handles.Clear();
            _debounce.Dispose();
        }
    }
}

/// <summary>The few CfgMgr32 calls needed, with the property ids spelled out.</summary>
internal static class Cm
{
    // CM_DRP_* registry property ids
    public const uint DESC = 1, HARDWAREID = 2, SERVICE = 5, CLASS = 8, MFG = 0xC, FRIENDLY = 0xD, LOCATION = 0xE;

    public delegate uint NotifyCallback(IntPtr hNotify, IntPtr context, int action, IntPtr eventData, uint eventDataSize);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Get_Device_ID_List_SizeW(out uint len, string? filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Get_Device_ID_ListW(string? filter, char[] buffer, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Locate_DevNodeW(out uint dn, string id, uint flags);
    [DllImport("cfgmgr32.dll")] public static extern int CM_Get_Parent(out uint parent, uint dn, uint flags);
    [DllImport("cfgmgr32.dll")] public static extern int CM_Get_Child(out uint child, uint dn, uint flags);
    [DllImport("cfgmgr32.dll")] public static extern int CM_Get_Sibling(out uint sib, uint dn, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Get_Device_IDW(uint dn, StringBuilder buf, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Get_DevNode_Registry_PropertyW(uint dn, uint prop, out uint type, byte[]? buf, ref uint len, uint flags);
    [DllImport("cfgmgr32.dll")] public static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint dn, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Request_Device_EjectW(uint dn, out int vetoType, StringBuilder vetoName, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid iface, string? deviceId, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Get_Device_Interface_ListW(ref Guid iface, string? deviceId, char[] buffer, uint len, uint flags);
    [DllImport("cfgmgr32.dll")] public static extern int CM_Register_Notification(IntPtr filter, IntPtr context, NotifyCallback callback, out IntPtr notify);
    [DllImport("cfgmgr32.dll")] public static extern int CM_Unregister_Notification(IntPtr notify);

    [StructLayout(LayoutKind.Sequential)] private struct DevPropKey { public Guid fmtid; public uint pid; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_DevNode_PropertyW(uint dn, ref DevPropKey key, out uint type, byte[]? buf, ref uint len, uint flags);

    public static readonly object BusReportedDesc = new DevPropKey { fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), pid = 4 };
    public static readonly object Address = new DevPropKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 30 };

    public static string PropStr(uint dn, object key)
    {
        var k = (DevPropKey)key;
        uint len = 0; CM_Get_DevNode_PropertyW(dn, ref k, out _, null, ref len, 0);
        if (len == 0) return "";
        var buf = new byte[len];
        return CM_Get_DevNode_PropertyW(dn, ref k, out _, buf, ref len, 0) == 0 ? Encoding.Unicode.GetString(buf, 0, (int)len).TrimEnd('\0') : "";
    }

    public static uint PropUInt(uint dn, object key)
    {
        var k = (DevPropKey)key;
        uint len = 4; var buf = new byte[4];
        return CM_Get_DevNode_PropertyW(dn, ref k, out _, buf, ref len, 0) == 0 ? BitConverter.ToUInt32(buf) : 0;
    }

    /// <summary>A text property (first string for multi-string values such as hardware ids).</summary>
    public static string Prop(uint dn, uint prop)
    {
        uint len = 0; CM_Get_DevNode_Registry_PropertyW(dn, prop, out _, null, ref len, 0);
        if (len == 0) return "";
        var buf = new byte[len];
        if (CM_Get_DevNode_Registry_PropertyW(dn, prop, out _, buf, ref len, 0) != 0) return "";
        return Encoding.Unicode.GetString(buf, 0, (int)len).TrimEnd('\0').Split('\0')[0];
    }

    public static string Id(uint dn)
    {
        var sb = new StringBuilder(400);
        CM_Get_Device_IDW(dn, sb, 400, 0);
        return sb.ToString();
    }

    public static IEnumerable<uint> Children(uint dn)
    {
        if (CM_Get_Child(out var c, dn, 0) != 0) yield break;
        while (true) { yield return c; if (CM_Get_Sibling(out c, c, 0) != 0) yield break; }
    }
}
