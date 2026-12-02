<p align="center">
  <img src="docs/images/logo.png" alt="USB WinTray logo" width="128">
</p>

<h1 align="center">USB WinTray</h1>

<p align="center">
  <b>Your USB-over-IP devices one click away, right from the Windows system tray.</b><br>
  One small tray app for <a href="https://www.virtualhere.com/">VirtualHere</a> and <a href="https://github.com/vadimgrn/usbip-win2">USB/IP</a> (usbip-win2) servers.
</p>

<p align="center">
  <img src="docs/images/tray-menu.png" alt="Tray menu with a device pop-out menu" width="520">
</p>

---

## Why

USB-over-IP clients for Windows are full windows (VirtualHere) or command lines (usbip-win2) that you have to find,
open and close again every time you want to attach a USB device from a remote server. **USB WinTray** puts all of it
where it belongs: in the tray. Left-click the icon, pick a device, done. No window, no clutter, nothing to babysit.

USB WinTray grew out of VirtualHereTray and still does everything it did. It now also speaks USB/IP, and it works with
either kind of server, with both side by side, or with none of the client software installed at all.

## Highlights

- **One click to your devices.** Every server and every device is in the tray menu, VirtualHere and USB/IP servers
  together. A coloured dot tells you who has it: green = used by you, orange = used by someone else (VirtualHere). Assigned
  COM ports are shown right in the menu.
- **VirtualHere and USB/IP in one list.** Add USB/IP servers by address under *Tools → Specify servers…* (USB/IP has no
  discovery). Their devices are listed and attached, detached and logged exactly like VirtualHere's. A device you attach
  with another tool, e.g. the usbip-win2 window, shows up too.
- **Works with whatever is installed.** No VirtualHere client? Nothing starts and nothing complains; only USB/IP is used.
  No usbip-win2? USB/IP servers and their devices are still listed (the app asks the server itself), you just cannot
  attach them until usbip-win2 is installed. Neither? You still get the tray menu, the Device Manager and the Local PC view.
- **Everything the VirtualHere client can do.** Use / stop using a device, auto-use (per device, per port, device + port or per
  server), device and server info, rename, auto-find, reverse lookup, manual servers, licences, "stop using all", and more.
- **Plays well with shared hardware.** VirtualHere devices held by a colleague show *In use by Alex at LAB-PC*, with a
  *Disconnect from user…* action.
- **Your own USB tree too (optional).** Switch on *Tools → Show local USB in Device Manager* in the tray menu and the
  Device Manager gets a collapsed *Local PC* branch at the top with this computer's USB root hubs, hubs and devices (names, IDs, COM
  ports), plus *Properties…*, device info, copy-ID and *Safely remove…*, and an *All device info (table)…* for the
  whole PC or for any hub (every device below it, hubs left out), without administrator rights.
- **A device log.** The Device Manager shows the tree on top and a log of everything that changes below it: servers, hubs
  and devices appearing or disappearing, devices being taken or released (or attached and detached, for USB/IP). Drag the
  bar between the two to give the log more or less room. Double-click a line (or use its context menu) to jump to that
  item in the tree, if it is still there. Hover a line's time for the full date. The log is kept in memory only, not
  across restarts; it keeps filling while the window is closed.
- **Use or release a whole server at once**, and see every device of a server in one sortable table you can copy
  straight into a spreadsheet.
- **Invisible VirtualHere backend.** The original VirtualHere client keeps doing the heavy lifting, but runs on a hidden
  desktop: no second window, no second tray icon, no pop-up dialogs. If it ever dies, USB WinTray restarts it.
- **Built for laptops and remote desktops.** Dock, undock, connect over RDP from a screen with different scaling, or drag a
  window to another monitor: icons, menus, tables and dialogs follow the display scaling live, and dialogs open next to
  where you clicked, always fully on screen.
- **Tiny and polite.** A tiny exe (well under 1 MB), per-user installer (no admin rights), starts with Windows if you want it to,
  and a single instance that just opens its window when you launch it again.

## Screenshots

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/tray-menu-in-use-by-other.png" alt="Device held by another user"><br>
      <sub>A VirtualHere device held by someone else, with <i>Disconnect from user…</i></sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/device-manager.png" alt="Device Manager window"><br>
      <sub>The Device Manager: servers of both kinds on top, the device log below</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/specify-servers.png" alt="Specify Servers dialog"><br>
      <sub><i>Specify servers…</i> handles VirtualHere and USB/IP servers</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/device-table.png" alt="All devices of a server in one table"><br>
      <sub>All devices of a server in one table (copy it with one click)</sub>
    </td>
  </tr>
  <tr>
    <td align="center" colspan="2">
      <img src="docs/images/device-manager-local-pc.png" alt="Device Manager with the Local PC branch" width="300"><br>
      <sub>Optional <i>Local PC</i> branch with this computer's hubs and devices</sub>
    </td>
  </tr>
</table>

<sub>All screenshots use made-up demo data, see <a href="#try-it-without-any-servers">demo mode</a>.</sub>

## Getting started

### Requirements

- Windows 10 or 11 (x64)
- [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) (x64). It is *not* bundled, which keeps the
  download tiny; the installer tells you if it is missing
- At least one of these, whichever your servers need (the app adapts to what it finds):
  - the [VirtualHere USB client for Windows](https://www.virtualhere.com/usb_client_software) (`vhui64.exe`) for VirtualHere servers
  - [usbip-win2](https://github.com/vadimgrn/usbip-win2/releases/latest) (`usbip.exe` and its driver) to attach devices of USB/IP servers

### Install

1. Download `USBWinTray-Setup-<version>.exe` from the
   [latest release](https://github.com/hello-world-dot-c/USBWinTray/releases/latest) and run it. It installs for
   the current user only: no administrator rights, nothing outside your profile.
2. Pick *Start USB WinTray when I sign in* if you want it always available, and launch it.
3. If Windows hides the new icon in the overflow area, drag it onto the taskbar.

> **The installer is not code-signed.** Windows SmartScreen may therefore warn that the publisher is unknown: choose
> *More info* → *Run anyway*. If you would rather not run a binary you did not build, [build it yourself](#build).

On first start USB WinTray looks for the VirtualHere client (one that is already running, or `%USERPROFILE%\Programs\VirtualHere`)
and starts it in the background, and for `usbip.exe` (usbip-win2's default folder or the `PATH`). If yours live somewhere
unusual, use *Tools → Locate VirtualHere client…* or *Locate usbip.exe…*. Settings of VirtualHereTray, if you had it, are taken over.

### Using it

| You want to… | Do this |
|---|---|
| Use or release a device | Left-click the tray icon → device → *Use this device* / *Stop using this device* |
| Add a USB/IP server | Tray menu → *Tools → Specify servers…* (or *Add a server…* while the list is empty): type its address (`host` or `host:3240`), choose *USB/IP*, *Add* |
| Add a VirtualHere server by address | The same dialog, choose *VirtualHere* (VirtualHere also finds servers on its own with auto-find) |
| Have a device connect automatically | Device menu → *Auto-use this device (any port / on this port)*, or *Auto-use any device on this port*. For VirtualHere devices the VirtualHere client does it; for USB/IP devices this app does (a server's port is the bus id of the socket, like `1-1.4`). It attaches the device when it shows up and is free, and does not undo a manual *Stop using* until the device reappears |
| Use every free device of a server | Click the server → *Use all devices on this server* |
| See details of all devices | Server menu → *All device info (table)…* |
| Get a USB/IP device's real name and serial number | Automatic: USB/IP servers only tell vendor and product ids, so the first time a device is attached its string descriptors (manufacturer, product, serial number) are read from it. It is named like VirtualHere names it and keeps that name after it is detached |
| Give a device your own name | Device menu → *Rename device…* (empty name resets it) |
| Forget a device | Device menu → *Forget device…*: stops using it, clears its auto-use settings and removes its custom name (USB/IP: also the name and serial read from it) |
| Take a device from someone else | VirtualHere device menu → *Disconnect from user…* (asks first) |
| Change global options | Tray menu → *Tools* (specify servers, local USB, *VirtualHere client* submenu with auto-find, reverse lookup, licences, …); in the Device Manager, right-click *USB Servers* for the same list |
| Get the classic tree view | Double-click the tray icon, or tray menu → *Device Manager…* |
| See what changed (devices or servers coming and going, devices taken, released, attached or detached) | The log in the lower part of the Device Manager; double-click a line to select its item in the tree, right-click for *Show in tree*, *Copy* and *Clear log* |
| See this PC's own USB hubs and devices | Tray menu → *Tools → Show local USB in Device Manager*, then expand *Local PC* at the top of the Device Manager (right-click a device for Properties, info, copy ID, *Safely remove…*; right-click *Local PC* or a hub for *All device info (table)…*) |
| Peek at the original VirtualHere window | *Tools → VirtualHere client → Show original VirtualHere window* |

Tray icon colour: **grey** no server connected · **blue** connected · **green** at least one device in use.

### Try it without any servers

```
USBWinTray.exe --demo
```

Starts the app with made-up VirtualHere and USB/IP servers and devices and never talks to a real client or server.
Clicking a device flips it between free and used, so you can explore every menu and window. The screenshots above come
from this mode.

## How it works

**VirtualHere.** USB WinTray does not reimplement the VirtualHere protocol. The real client keeps owning the server
connections and the USB driver; this app drives it through [the client's documented IPC channel](https://www.virtualhere.com/client_api) (the named pipe behind
`vhui64.exe -t "<command>"`). It polls the full client state every two seconds, only redraws what changed, and sends
commands such as `USE`, `STOP USING` or `AUTO USE DEVICE`. If the client is not running it is started on a private,
never-displayed Windows desktop, so none of its windows or dialogs ever reach your screen.

**USB/IP.** USB/IP servers are not discovered; you add them by address. The app asks each server for its exported devices
over the USB/IP protocol itself (a plain TCP request to port 3240, every few seconds), so the list needs no extra software.
Attaching and detaching, and telling which devices are attached right now, go through `usbip.exe` of
[usbip-win2](https://github.com/vadimgrn/usbip-win2), which owns the driver: `usbip attach`, `usbip detach` and `usbip port`.
Vendor and product names come from `usbip.exe` too, since the protocol only carries ids. Servers of devices that are
attached but that you did not add (say, attached from the usbip-win2 window) are shown as well, for as long as the
devices stay attached.

The optional *Local PC* branch reads the PC's own USB tree from Windows (the CfgMgr32 device-tree API: no driver, no
administrator rights). Windows tells the app when devices arrive or leave, so the tree updates by itself. Devices you
attach through VirtualHere or USB/IP appear under the virtual host controller of that software; those controllers are left
out, because those devices are already listed under their server.

## Build

You need the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0). For the installer also
[Inno Setup 6](https://jrsoftware.org/isinfo.php).

```
dotnet build -c Release                      # build and run from bin\Release\net9.0-windows
installer\build.ps1                          # publish a single-file exe and compile the installer
```

The installer ends up in `installer\output\`. The publish step is framework-dependent on purpose
(`--self-contained false`): the exe stays around 200 KB and relies on the installed .NET Desktop Runtime.

### Project layout

| File | What it does |
|---|---|
| `Program.cs` | single instance, `--demo` and `--restarted` handling |
| `TrayApp.cs` | the tray icon and its menu; follows display changes |
| `Controller.cs` | settings, polling both kinds of servers, actions, keeping the VirtualHere client alive |
| `Model.cs` | servers and devices as the UI sees them, whichever software they come from |
| `VhClient.cs` | talks to the VirtualHere client's pipe and parses its state |
| `UsbIp.cs` | USB/IP: the protocol request for a server's devices, the `usbip.exe` wrapper, and the monitor that merges both |
| `Menus.cs` | device, server and tools menus (shared by tray and windows) |
| `ManagerForm.cs`, `DeviceTableWindow.cs` | the Device Manager and the device table |
| `DpiForm.cs`, `Dialogs.cs`, `Icons.cs`, `MenuRenderer.cs` | DPI-aware windows, dialogs, icons and menu drawing |
| `DeviceLog.cs` | the in-memory log of server, hub and device changes shown in the Device Manager |
| `LocalUsb.cs` | the optional Local PC branch: reads this computer's USB hubs and devices |
| `DemoData.cs` | the made-up data behind `--demo` |
| `installer/` | Inno Setup script, build script, icon generator |

## Notes

- The Device Manager and the device tables remember where you put them, how big they are, the log splitter, column widths and sort order, across closing and re-opening them. This is kept in memory only: a restart of the app starts from the defaults again.
- Settings (including your USB/IP servers, device nicknames, auto-use settings and where you left the Device Manager window: position, size and divider, which are ignored if that spot is no longer on a screen) live in `%APPDATA%\USBWinTray\settings.json`; the last
  unexpected error is written to `last-error.txt` next to it.
- Uninstalling removes USB WinTray only. The VirtualHere client it started keeps running, so your connected devices
  stay connected; devices attached through usbip-win2 stay attached as well.
- **VirtualHere** is a product and trademark of [VirtualHere Pty Ltd.](https://www.virtualhere.com/) **usbip-win2** is an
  independent open-source project ([vadimgrn/usbip-win2](https://github.com/vadimgrn/usbip-win2)). This project is an
  independent front end and is not affiliated with or endorsed by either. Licensing of the VirtualHere client and servers is theirs.
