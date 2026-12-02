using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace USBWinTray;

/// <summary>What a USB device says about itself in its string descriptors (the USB/IP protocol only carries ids).</summary>
public sealed class UsbDescriptorInfo
{
    public string Manufacturer { get; set; } = "";
    public string Product { get; set; } = "";
    public string Serial { get; set; } = "";
    public int VendorId { get; set; }
    public int ProductId { get; set; }
    public string Interfaces { get; set; } = "";     // "ff/ff/ff, 08/06/50": class/subclass/protocol of every interface, from the configuration descriptor
    public string Path { get; set; } = "";           // the device's path on the server (the server only tells it while the device is not attached)
    public int Speed { get; set; }                   // 1 low, 2 full, 3 high, 4 wireless, 5 super
}

/// <summary>
/// Reads the string descriptors (manufacturer, product, serial number) of a device that is attached through USB/IP. Once attached,
/// the device is an ordinary device of the USB/IP virtual host controller and its control transfers go to the real hardware, so
/// asking the virtual root hub for the descriptors works like for any local device: no driver, no administrator rights.
/// This is what the VirtualHere client shows before a device is used; for USB/IP it is only possible after the first attach.
/// </summary>
public static class UsbDescriptors
{
    private static readonly Guid HubInterface = new("F18A0E88-C30C-11D0-8815-00A0C906BED8");     // GUID_DEVINTERFACE_USB_HUB

    private sealed record Candidate(uint DevNode, string HubId, uint Port, int Vid, int Pid);

    /// <summary>
    /// The descriptors of the device with the given ids attached at the given port of the USB/IP virtual host controller.
    /// Null if it is not there (yet) or cannot be read; <paramref name="comPort"/> is the COM port its driver provides, if any.
    /// </summary>
    public static UsbDescriptorInfo? Read(int vid, int pid, int hubPort, out string comPort)
    {
        comPort = "";
        if (Controller.Demo) return null;
        try
        {
            var c = Find(vid, pid, hubPort);
            if (c == null) return null;
            comPort = LocalUsb.ComPortOf(c.DevNode);
            return ReadFrom(c);
        }
        catch (Exception ex) { Controller.Log(ex); return null; }
    }

    /// <summary>The COM port of an attached device (empty if it has none, or Windows has not set it up yet).</summary>
    public static string FindComPort(int vid, int pid, int hubPort)
    {
        if (Controller.Demo) return "";
        try { var c = Find(vid, pid, hubPort); return c == null ? "" : LocalUsb.ComPortOf(c.DevNode); }
        catch { return ""; }
    }

    // ---- finding the device in Windows' device tree ----------------------------------------------------------------------

    /// <summary>The devices directly at the ports of the USB/IP virtual root hubs (not VirtualHere's, not real ones).</summary>
    private static Candidate? Find(int vid, int pid, int hubPort)
    {
        var found = new List<Candidate>();
        Cm.CM_Get_Device_ID_List_SizeW(out var len, "USB", 0x1 | 0x100);
        var buf = new char[len];
        Cm.CM_Get_Device_ID_ListW("USB", buf, len, 0x1 | 0x100);
        foreach (var hubId in new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!hubId.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)) continue;
            if (Cm.CM_Locate_DevNodeW(out var hub, hubId, 0) != 0) continue;
            Cm.CM_Get_Parent(out var hc, hub, 0);
            if (!Cm.Id(hc).StartsWith(@"ROOT\USB", StringComparison.OrdinalIgnoreCase)) continue;       // a real controller
            if (Cm.Prop(hc, Cm.DESC).Contains("VirtualHere", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var child in Cm.Children(hub))
            {
                var id = Cm.Id(child);
                if (!id.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase) || id.Contains("&MI_", StringComparison.OrdinalIgnoreCase)) continue;
                var m = System.Text.RegularExpressions.Regex.Match(id, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                int v = Convert.ToInt32(m.Groups[1].Value, 16), p = Convert.ToInt32(m.Groups[2].Value, 16);
                if (v == vid && p == pid) found.Add(new Candidate(child, hubId, Cm.PropUInt(child, Cm.Address), v, p));
            }
        }
        if (found.Count <= 1) return found.FirstOrDefault();
        return found.FirstOrDefault(f => f.Port == hubPort);        // several of the same kind: the port tells them apart
    }

    // ---- asking the hub ------------------------------------------------------------------------------------------------------

    private const uint IoctlGetNodeConnectionInfoEx = 0x220448;
    private const uint IoctlGetDescriptorFromNodeConnection = 0x220410;

    private static UsbDescriptorInfo? ReadFrom(Candidate c)
    {
        var path = HubPath(c.HubId);
        if (path == null) return null;
        using var h = CreateFileW(path, 0x40000000 /*GENERIC_WRITE*/, 2 /*FILE_SHARE_WRITE*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);
        if (h.IsInvalid) return null;

        // USB_NODE_CONNECTION_INFORMATION_EX: index (4), device descriptor (18), ...
        var info = new byte[128];
        BitConverter.GetBytes(c.Port).CopyTo(info, 0);
        if (!DeviceIoControl(h, IoctlGetNodeConnectionInfoEx, info, info.Length, info, info.Length, out _, IntPtr.Zero)) return null;
        int vid = info[12] | (info[13] << 8), pid = info[14] | (info[15] << 8);          // idVendor / idProduct, at 4 + 8 / 4 + 10
        if (vid != c.Vid || pid != c.Pid) return null;                                    // another device took the port
        int iManufacturer = info[4 + 14], iProduct = info[4 + 15], iSerial = info[4 + 16];

        int lang = FirstLanguage(h, c.Port);
        return new UsbDescriptorInfo
        {
            VendorId = vid, ProductId = pid,
            Manufacturer = iManufacturer == 0 ? "" : ReadString(h, c.Port, iManufacturer, lang),
            Product = iProduct == 0 ? "" : ReadString(h, c.Port, iProduct, lang),
            Serial = iSerial == 0 ? "" : ReadString(h, c.Port, iSerial, lang),
            Interfaces = ReadInterfaces(h, c.Port),
        };
    }

    private static int FirstLanguage(SafeFileHandle h, uint port)
    {
        var d = GetDescriptor(h, port, 3, 0, 0);
        return d != null && d.Length >= 4 ? d[2] | (d[3] << 8) : 0x0409;
    }

    private static string ReadString(SafeFileHandle h, uint port, int index, int lang)
    {
        var d = GetDescriptor(h, port, 3, index, lang);
        if (d == null || d.Length < 2) return "";
        int n = Math.Min(d[0], d.Length) - 2;
        return n <= 0 ? "" : Clean(Encoding.Unicode.GetString(d, 2, n & ~1));
    }

    /// <summary>Class, subclass and protocol of the interfaces (first alternate setting) from the configuration descriptor.</summary>
    private static string ReadInterfaces(SafeFileHandle h, uint port)
    {
        var head = GetDescriptor(h, port, 2, 0, 0, 9);
        if (head == null || head.Length < 4) return "";
        var d = GetDescriptor(h, port, 2, 0, 0, Math.Clamp(head[2] | (head[3] << 8), 9, 1024)) ?? head;
        var list = new List<string>();
        for (int o = 0; o + 9 <= d.Length && d[o] > 0; o += d[o])
            if (d[o + 1] == 4 && d[o + 3] == 0) list.Add($"{d[o + 5]:x2}/{d[o + 6]:x2}/{d[o + 7]:x2}");
        return string.Join(", ", list);
    }

    /// <summary>A GET_DESCRIPTOR control request through the hub (type 3 = string, 2 = configuration). The descriptor itself, or null.</summary>
    private static byte[]? GetDescriptor(SafeFileHandle h, uint port, int type, int index, int lang, int max = 255)
    {
        const int header = 12;
        var req = new byte[header + max];
        BitConverter.GetBytes(port).CopyTo(req, 0);
        req[4] = 0x80;                                   // device to host, standard, device
        req[5] = 6;                                      // GET_DESCRIPTOR
        BitConverter.GetBytes((ushort)((type << 8) | index)).CopyTo(req, 6);
        BitConverter.GetBytes((ushort)lang).CopyTo(req, 8);
        BitConverter.GetBytes((ushort)max).CopyTo(req, 10);
        var res = new byte[req.Length];
        if (!DeviceIoControl(h, IoctlGetDescriptorFromNodeConnection, req, req.Length, res, res.Length, out int got, IntPtr.Zero)) return null;
        got -= header;
        if (got < 2 || res[header + 1] != type) return null;
        return res.AsSpan(header, Math.Min(got, max)).ToArray();
    }

    private static string Clean(string s) => System.Text.RegularExpressions.Regex.Replace(s.Replace('\0', ' ').Trim(), @"\s{2,}", " ");

    private static string? HubPath(string hubInstanceId)
    {
        var g = HubInterface;
        if (Cm.CM_Get_Device_Interface_List_SizeW(out var len, ref g, hubInstanceId, 0) != 0 || len < 2) return null;
        var buf = new char[len];
        if (Cm.CM_Get_Device_Interface_ListW(ref g, hubInstanceId, buf, len, 0) != 0) return null;
        return new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inSize, byte[] output, int outSize, out int returned, IntPtr overlapped);
}
