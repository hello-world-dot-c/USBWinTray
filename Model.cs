namespace USBWinTray;

public enum DeviceState { Unknown = 0, Available = 1, Connecting = 2, InUseByMe = 3, InUseByOther = 4, Unavailable = 5 }

/// <summary>Which kind of software a server (and its devices) is reached through.</summary>
public enum ServerKind { VirtualHere, UsbIp }

public sealed class UsbDevice
{
    public ServerKind Kind;
    public string Address = "";          // VirtualHere: "WORKBENCH.104"; USB/IP: "host:3240/1-1.4"
    public string Vendor = "";
    public string Product = "";
    public string Nickname = "";
    public string Serial = "";
    public string BoundClient = "";
    public string ClientId = "";         // "(user)" of whoever holds the device
    public string BoundIp = "";
    public string AutoUse = "not-set";
    public string ComPort = "";
    public int VendorId, ProductId;
    public int InterfaceClass, InterfaceSubClass, InterfaceProtocol;
    public int NumPorts;
    public DeviceState State;
    public string DevId = "";            // the id part of the address, same on every entry of a duplicated server (USB/IP: the bus id)
    public string BoundUuid = "";
    public string ReleaseAddress = "";   // address to use for "stop using" (differs only when held via a hidden duplicate entry)

    // USB/IP only
    public string BusId = "";            // the server's bus id, e.g. "1-1.4"
    public string SysPath = "";          // the device's path on the server
    public int Speed;                    // 1 low, 2 full, 3 high, 4 wireless, 5 super
    public int HubPort;                  // port of the local virtual host controller while the device is attached (0 = not attached)
    public string Interfaces = "";       // "ff/ff/ff, 08/06/50": class/subclass/protocol of every interface
    public bool NameFromDevice;          // the names and serial come from the device's own string descriptors (read after an attach)

    public bool IsUsbIp => Kind == ServerKind.UsbIp;

    public string DisplayName => !string.IsNullOrWhiteSpace(Nickname) ? Nickname.Trim() : Product.Trim();
    public bool AutoUseEnabled => !string.IsNullOrEmpty(AutoUse) && AutoUse != "not-set";
    public bool InUseByMe => State == DeviceState.InUseByMe;

    /// <summary>Who holds the device, e.g. "Alex at LAB-PC" (empty if unknown or hidden by the server).</summary>
    public string HolderText
    {
        get
        {
            var user = ClientId.Trim().Trim('(', ')').Trim();
            var host = !string.IsNullOrWhiteSpace(BoundClient) ? BoundClient.Trim() : BoundIp;
            if (user.Length > 0 && host.Length > 0) return $"{user} at {host}";
            return user.Length > 0 ? user : host;
        }
    }

    /// <summary>The original client's wording: "In use by Alex at LAB-PC".</summary>
    public string InUseByText => HolderText.Length > 0 ? "In use by " + HolderText : "In use by another client";
}

public sealed class UsbServer
{
    public ServerKind Kind;
    public string Name = "";
    public string Host = "";
    public string Hostname = "";
    public int Port;
    public int ConnectionState;          // 3 = logged in / connected
    public bool Error;
    public string ErrorText = "";        // USB/IP: why the server cannot be reached
    public int MaxDevices;               // license limit (0 = unlimited)
    public string Serial = "";           // identifies the server (USB/IP: "usbip:host:port")
    public string ConnUuid = "";
    public int ConnectionId;
    public bool Implicit;                // USB/IP: not in the list of servers, only known because a device of it is attached
    public List<UsbDevice> Devices = new();

    public bool Connected => ConnectionState == 3 && !Error;
    // The address prefix VirtualHere uses in "<hostname>.<id>" device addresses.
    public string AddressPrefix => Hostname;
    public bool IsUsbIp => Kind == ServerKind.UsbIp;

    /// <summary>The name shown in menus, the tree and the log: the server's name and which kind of server it is, since both kinds are listed together.</summary>
    public string Title => Name + (Kind == ServerKind.UsbIp ? " (USB/IP)" : " (VirtualHere)");
}

/// <summary>Every server and device known right now, from VirtualHere and USB/IP together.</summary>
public sealed class UsbState
{
    public List<UsbServer> Servers = new();
    public bool AutoFind, AutoUseAll, ReverseLookup, ReverseSslLookup;     // VirtualHere client options
    public bool RunningAsService;
    public IEnumerable<UsbDevice> AllDevices => Servers.SelectMany(s => s.Devices);
    public int InUseCount => AllDevices.Count(d => d.InUseByMe);
}
