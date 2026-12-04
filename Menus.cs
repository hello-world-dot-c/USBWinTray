namespace USBWinTray;

/// <summary>Builds the menu items shared by the tray menu and the manager window's context menus.</summary>
public static class Menus
{
    private static ToolStripMenuItem Item(string text, Func<Task> action, bool check = false, bool enabled = true, Image? image = null)
    {
        var mi = new ToolStripMenuItem(text) { Checked = check, Enabled = enabled, Image = image };
        var button = MouseButtons.None;
        mi.MouseDown += (_, e) => button = e.Button;    // Click is raised for right-clicks too
        mi.Click += async (_, _) =>
        {
            if (button == MouseButtons.Right) return;
            Dialogs.SetAnchor();
            try { await action(); }
            catch (Exception ex) { Controller.Log(ex); Dialogs.Message(ex.Message, "USB WinTray", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        return mi;
    }

    public static ToolStripItem[] Device(Controller c, UsbDevice d)
    {
        if (d.IsUsbIp) return UsbIpDevice(c, d);
        var server = c.ServerOf(d);
        var items = new List<ToolStripItem>();
        if (d.State == DeviceState.InUseByOther)
        {
            items.Add(Item(d.InUseByText, () => Task.CompletedTask, enabled: false));
            items.Add(Item("Disconnect from user…", () => c.DisconnectUserAsync(d)));
        }
        else
        {
            var inUse = d.State is DeviceState.InUseByMe or DeviceState.Connecting;
            items.Add(Item(inUse ? "Stop using this device" : "Use this device", () => c.ToggleDeviceAsync(d)));
        }
        items.Add(new ToolStripSeparator());
        items.Add(Item("Auto-use this device (any port)", () => c.RunAsync(x => x.AutoUseDeviceAsync(d.Address), "Auto-use"), d.AutoUse == "device"));
        items.Add(Item("Auto-use this device on this port", () => c.RunAsync(x => x.AutoUseDevicePortAsync(d.Address), "Auto-use"), d.AutoUse == "devicePort"));
        items.Add(Item("Auto-use any device on this port", () => c.RunAsync(x => x.AutoUsePortAsync(d.Address), "Auto-use"), d.AutoUse == "port"));
        items.Add(new ToolStripSeparator());
        items.Add(Item("Device info…", async () =>
        {
            var info = await c.Client.DeviceInfoAsync(d.Address);
            Dialogs.Text(d.DisplayName, info);
        }));
        items.Add(Item("Rename device…", async () =>
        {
            var n = Dialogs.Input("Rename device", "Nickname for " + d.Product.Trim() + " (empty to reset):", d.Nickname, allowEmpty: true);
            if (n != null) await c.RunAsync(x => x.RenameDeviceAsync(d.Address, n), "Rename failed");
        }));
        items.Add(RemoveDevice(c, d));
        return items.ToArray();
    }

    /// <summary>"Forget device": stop using it, clear its auto-use settings, remove its custom names.</summary>
    private static ToolStripMenuItem RemoveDevice(Controller c, UsbDevice d) =>
        Item("Forget device…", async () =>
        {
            var what = d.IsUsbIp
                ? "stop using it, clear its auto-use settings, and remove its custom name and the name and serial number read from it"
                : "stop using it, clear its auto-use settings and remove its custom name";
            if (Dialogs.Message($"Forget \"{d.DisplayName}\"?\n\nThis will {what}. The device itself stays on the server.",
                    "Forget device", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                await c.RemoveDeviceAsync(d);
        }, enabled: Controller.CanRemove(d));

    // ---- USB/IP ----------------------------------------------------------------------------------------------------------

    private static bool HasAuto(UsbDevice d, string mode) => d.AutoUse.Split(',').Contains(mode);

    private static ToolStripItem[] UsbIpDevice(Controller c, UsbDevice d)
    {
        var server = c.ServerOf(d);
        return new ToolStripItem[]
        {
            Item(d.InUseByMe ? "Stop using this device" : "Use this device", () => c.ToggleDeviceAsync(d)),
            new ToolStripSeparator(),
            Item("Auto-use this device (any port)", () => c.ToggleUsbIpAutoUseAsync(d, "device"), HasAuto(d, "device")),
            Item("Auto-use this device on this port", () => c.ToggleUsbIpAutoUseAsync(d, "devicePort"), HasAuto(d, "devicePort")),
            Item("Auto-use any device on this port", () => c.ToggleUsbIpAutoUseAsync(d, "port"), HasAuto(d, "port")),
            new ToolStripSeparator(),
            Item("Device info…", () => { Dialogs.Text(d.DisplayName, UsbIpDeviceInfo(d, server)); return Task.CompletedTask; }),
            Item("Rename device…", async () =>
            {
                if (server == null) return;
                var n = Dialogs.Input("Rename device", $"Nickname for {d.Vendor} {d.VendorId:X4}:{d.ProductId:X4} (empty to reset):", d.Nickname, allowEmpty: true);
                if (n != null) await c.RenameUsbIpDeviceAsync(server, d, n);
            }),
            RemoveDevice(c, d),
        };
    }

    private static string UsbIpDeviceInfo(UsbDevice d, UsbServer? s)
    {
        var lines = new List<string>
        {
            "Name:        " + d.DisplayName,
            "Vendor:      " + (d.Vendor.Length > 0 ? d.Vendor : "unknown"),
            "Vendor ID:   " + $"0x{d.VendorId:x4}",
            "Product ID:  " + $"0x{d.ProductId:x4}",
            "Serial:      " + (d.Serial.Length > 0 ? d.Serial : "-"),
            "Bus ID:      " + d.BusId,
            "Server:      " + (s != null ? $"{s.Name} ({s.Host}:{s.Port})" : ""),
            "Path:        " + d.SysPath,
        };
        if (d.Speed > 0) lines.Add("Speed:       " + UsbIp.SpeedText(d.Speed));
        if (d.Interfaces.Length > 0) lines.Add("Interfaces:  " + d.Interfaces + "  (class/subclass/protocol)");
        if (d.ComPort.Length > 0) lines.Add((d.ComPort.Contains(',') ? "COM ports:   " : "COM port:    ") + d.ComPort);
        if (d.AutoUseEnabled) lines.Add("Auto-use:    " + string.Join(", ", d.AutoUse.Split(',').Select(m => m switch { "device" => "this device (any port)", "devicePort" => "this device on this port", "port" => "any device on this port", _ => m })));
        lines.Add("State:       " + (d.InUseByMe ? "attached to this PC" + (d.HubPort > 0 ? $" (USB/IP port {d.HubPort})" : "") : "available"));
        if (!d.NameFromDevice)
            lines.Add("\nThe server only reports ids. The device's own name and serial number are read from it once it has been attached.");
        return string.Join("\n", lines);
    }

    private static ToolStripItem[] UsbIpServer(Controller c, UsbServer s) => new ToolStripItem[]
    {
        Item("Use all devices on this server", () => c.UseAllAsync(s), enabled: s.Connected && s.Devices.Any(d => d.State == DeviceState.Available)),
        Item("Stop using all devices on this server", () => c.StopUsingAllAsync(s), enabled: s.Devices.Any(d => d.InUseByMe)),
        new ToolStripSeparator(),
        Item("All device info (table)…", () => { Dialogs.DeviceTable(s); return Task.CompletedTask; }, enabled: s.Devices.Count > 0),
        Item("Server info…", () =>
        {
            var lines = new List<string>
            {
                "Name:     " + s.Name,
                "Type:     USB/IP",
                "Address:  " + $"{s.Host}:{s.Port}",
                "State:    " + (s.Connected ? "connected" : "not connected" + (s.ErrorText.Length > 0 ? " – " + s.ErrorText : "")),
                "Devices:  " + s.Devices.Count,
                "Client:   " + (c.IpMonitor.ExePath ?? "USB/IP client (usbip-win2) not found: devices can be listed but not attached"),
            };
            if (s.Implicit) lines.Add("\nNot in your list of servers: it is shown because one of its devices is attached.");
            Dialogs.Text(s.Name, string.Join("\n", lines));
            return Task.CompletedTask;
        }),
        Item("Rename server…", async () =>
        {
            var n = Dialogs.Input("Rename server", "New name for " + s.Name + ":", s.Name);
            if (n != null) await c.RenameUsbIpServerAsync(s, n);
        }, enabled: !s.Implicit),
        Item("Refresh", () => c.RefreshUsbIpAsync(force: true)),
        new ToolStripSeparator(),
        Item("Remove server", async () =>
        {
            if (Dialogs.Message($"Remove \"{s.Name}\" from the list of servers?\n\nDevices attached from it stay attached.", "Remove server",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                await c.RemoveUsbIpServerAsync(s.Serial);
        }, enabled: !s.Implicit),
    };

    // ---- VirtualHere -----------------------------------------------------------------------------------------------------

    public static ToolStripItem[] Server(Controller c, UsbServer s)
    {
        if (s.IsUsbIp) return UsbIpServer(c, s);
        var hostPort = s.Hostname + ":" + s.Port;
        var anyInUse = s.Devices.Any(d => d.InUseByMe);
        var allAuto = s.Devices.Count > 0 && s.Devices.All(d => d.AutoUse == "server");
        return new ToolStripItem[]
        {
            Item("Use all devices on this server", () => c.UseAllAsync(s),
                enabled: s.Connected && s.Devices.Any(d => d.State == DeviceState.Available)),
            Item("Stop using all devices on this server", () => c.StopUsingAllAsync(s), enabled: anyInUse),
            Item("Auto-use all devices on this server", () => c.RunAsync(x => x.AutoUseHubAsync(s.Name), "Auto-use"), allAuto),
            new ToolStripSeparator(),
            Item("All device info (table)…", () => { Dialogs.DeviceTable(s); return Task.CompletedTask; }, enabled: s.Devices.Count > 0),
            Item("Server info…", async () => Dialogs.Text(s.Name, await c.Client.ServerInfoAsync(s.Name))),
            Item("Rename server…", async () =>
            {
                var n = Dialogs.Input("Rename server", "New name for " + s.Name + ":", s.Name);
                if (n != null) await c.RunAsync(x => x.RenameServerAsync(hostPort, n), "Rename failed");
            }),
        };
    }

    /// <summary>The global options (Tools menu equivalent).</summary>
    public static ToolStripItem[] Tools(Controller c)
    {
        var st = c.State;
        var items = new List<ToolStripItem>
        {
            Item("Specify servers…", () => Dialogs.ServersAsync(c)),
            Item("Show local USB in Device Manager", () => c.SetShowLocalUsbAsync(!c.Settings.ShowLocalUsb), c.Settings.ShowLocalUsb),
            new ToolStripSeparator(),
            Item("Stop using all devices", () => c.StopUsingAllAsync(), enabled: st.InUseCount > 0),
        };

        // The options of the VirtualHere client, only if there is one on this PC
        if (c.VhInstalled)
        {
            bool online = c.VhOnline;
            var vh = new ToolStripMenuItem("VirtualHere client");
            vh.DropDownItems.AddRange(new ToolStripItem[]
            {
                Item("Auto-find servers", () => c.RunAsync(x => x.ToggleAutoFindAsync(), "Auto-find"), st.AutoFind, online),
                Item("Auto-use all devices", () => c.RunAsync(x => x.ToggleAutoUseAllAsync(), "Auto-use all"), st.AutoUseAll, online),
                Item("Reverse lookup", () => c.RunAsync(x => x.ToggleReverseAsync(), "Reverse lookup"), st.ReverseLookup, online),
                Item("Reverse SSL lookup", () => c.RunAsync(x => x.ToggleSslReverseAsync(), "Reverse SSL lookup"), st.ReverseSslLookup, online),
                new ToolStripSeparator(),
                Item("Licenses…", () => Dialogs.LicensesAsync(c), enabled: online),
                Item("Clear all auto-use settings", () => c.RunAsync(x => x.AutoUseClearAllAsync(), "Auto-use"), enabled: online),
                new ToolStripSeparator(),
                Item("Show original VirtualHere window", () => c.ShowOriginalClientAsync()),
                Item("Shut down VirtualHere client", async () =>
                {
                    if (Dialogs.Message("Disconnect from all servers and shut down the VirtualHere client?", "VirtualHere",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        await c.ShutdownClientAsync();
                }, enabled: online),
            });
            items.Add(new ToolStripSeparator());
            items.Add(vh);
        }

        items.Add(new ToolStripSeparator());
        items.Add(Item("Locate VirtualHere client…", () =>
        {
            var path = PickExe("Locate the VirtualHere client (vhui64.exe)", "VirtualHere client|vhui*.exe|All executables|*.exe", c.ClientPath);
            if (path != null) { c.Settings.ClientPath = path; c.Settings.Save(); }
            return Task.CompletedTask;
        }));
        items.Add(Item("Locate usbip.exe…", () =>
        {
            var path = PickExe("Locate the USB/IP client (usbip.exe of usbip-win2)", "USB/IP client|usbip.exe|All executables|*.exe", c.IpMonitor.ExePath);
            if (path != null) c.SetUsbIpPath(path);
            return Task.CompletedTask;
        }));
        return items.ToArray();
    }

    private static string? PickExe(string title, string filter, string? current)
    {
        using var dlg = new OpenFileDialog { Title = title, Filter = filter, FileName = current ?? "" };
        return dlg.ShowDialog() == DialogResult.OK ? dlg.FileName : null;
    }

    // ---- the PC's own USB tree (Device Manager, "Local PC") ----------------------------------------------------

    /// <summary>The "Local PC" node itself.</summary>
    public static ToolStripItem[] LocalPc(Controller c, Action refresh, Func<IReadOnlyList<LocalUsbNode>> roots) => new ToolStripItem[]
    {
        Item("All device info (table)…", () => { Dialogs.LocalDeviceTable("Local PC", roots()); return Task.CompletedTask; },
            enabled: LocalUsb.DevicesBelow(roots()).Any()),
        new ToolStripSeparator(),
        Item("Refresh", () => { refresh(); return Task.CompletedTask; }),
        new ToolStripSeparator(),
        Item("Hide local USB in Device Manager", () => c.SetShowLocalUsbAsync(false)),
    };

    /// <summary>A root hub, hub or device of the local tree. Only things Windows allows without administrator rights.</summary>
    public static ToolStripItem[] LocalDevice(Controller c, LocalUsbNode n)
    {
        var items = new List<ToolStripItem>();
        if (n.Kind != LocalKind.Device)       // root hubs and hubs: one table with every device below them
        {
            items.Add(Item("All device info (table)…", () => { Dialogs.LocalDeviceTable(n.Name, new[] { n }); return Task.CompletedTask; },
                enabled: LocalUsb.DevicesBelow(n.Children).Any()));
            items.Add(new ToolStripSeparator());
        }
        items.AddRange(new ToolStripItem[]
        {
            Item("Properties…", () => { LocalUsb.ShowProperties(n.InstanceId); return Task.CompletedTask; }),
            Item("Device info…", () => { Dialogs.Text(n.Name, LocalUsb.InfoText(n)); return Task.CompletedTask; }),
            new ToolStripSeparator(),
        });
        if (n.Kind != LocalKind.RootHub && n.VidPid.Length > 0)
            items.Add(Item("Copy VID:PID", () => { Clipboard.SetText(n.VidPid); return Task.CompletedTask; }));
        items.Add(Item("Copy instance ID", () => { Clipboard.SetText(n.InstanceId); return Task.CompletedTask; }));
        if (n.HardwareId.Length > 0)
            items.Add(Item("Copy hardware ID", () => { Clipboard.SetText(n.HardwareId); return Task.CompletedTask; }));
        if (n.Kind == LocalKind.Device)
        {
            items.Add(new ToolStripSeparator());
            items.Add(Item("Safely remove…", () =>
            {
                if (Dialogs.Message($"Ask Windows to safely remove \"{n.Name}\"?\n\nThe device is disconnected from this PC until it is plugged in again.",
                        "Safely remove", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return Task.CompletedTask;
                var error = LocalUsb.Eject(n.InstanceId);
                if (error.Length > 0) Dialogs.Message(error, "Safely remove", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return Task.CompletedTask;
            }));
        }
        return items.ToArray();
    }
}
