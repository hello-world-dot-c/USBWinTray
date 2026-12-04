namespace USBWinTray;

/// <summary>
/// One table with the details of a list of devices: all devices of a VirtualHere server, or the devices below a hub or
/// below the whole "Local PC". A <see cref="DpiForm"/> so it keeps the right size when it is
/// dragged to a monitor with another DPI: the base class scales the window from its 96-dpi size, and the grid refits
/// its columns and rows to the new font.
/// </summary>
public sealed class DeviceTableWindow : DpiForm
{
    private readonly DataGridView _grid;
    private bool _fitted;

    // Where the window was, how big, how wide its columns were and how it was sorted when it was last closed. Kept per kind
    // of table (server / local) for as long as the app runs, so it opens the way the user left it. Sizes are in 96-dpi
    // units so they come back right on a monitor with another scaling. Not saved across restarts.
    private sealed record Layout(Point Location, SizeF LogicalSize, int[] ColumnWidths, bool UserSized, int SortColumn, System.ComponentModel.ListSortDirection SortDirection);
    private static readonly Dictionary<string, Layout> Remembered = new();
    private readonly string _kind;
    private Layout? _layout;                // the remembered layout this window is restoring, if any
    private bool _restored;                 // position and size come from it (not from the click)
    private int _widthsDpi;                 // DPI the column widths are expressed in once the user may resize them
    private bool _userSized, _settingWidths; // the user dragged a column (otherwise the widths just fit the content)

    public DeviceTableWindow(UsbServer server) : this(server.Name + " – devices",
        server.IsUsbIp ? UsbIpColumns : ServerColumns, server.IsUsbIp ? UsbIpRows(server) : ServerRows(server)) { }

    /// <summary>The devices at and below the given local nodes (hubs themselves are not listed).</summary>
    public static DeviceTableWindow ForLocal(string title, IEnumerable<LocalUsbNode> below) =>
        new(title + " – devices", LocalColumns, LocalRows(LocalUsb.DevicesBelow(below)));

    private static readonly string[] ServerColumns =
        { "Device", "Vendor", "Product", "Vendor ID", "Product ID", "Serial", "Address", "In use by", "COM ports", "Auto-use" };

    private static readonly string[] LocalColumns =
        { "Device", "Vendor", "Vendor ID", "Product ID", "Serial", "Connected to", "Port", "Interfaces", "COM ports", "Driver", "Status", "Instance ID" };

    private static readonly string[] UsbIpColumns =
        { "Device", "Vendor", "Product", "Vendor ID", "Product ID", "Bus ID", "Speed", "Interfaces", "In use by", "Path on server" };

    private static IEnumerable<string[]> UsbIpRows(UsbServer server)
    {
        foreach (var d in server.Devices)
            yield return new[] { d.DisplayName, d.Vendor, d.Product.Trim(), $"0x{d.VendorId:x4}", $"0x{d.ProductId:x4}", d.BusId,
                UsbIp.SpeedText(d.Speed), d.Interfaces, d.InUseByMe ? "You" : "No one", d.SysPath };
    }

    private static IEnumerable<string[]> ServerRows(UsbServer server)
    {
        foreach (var d in server.Devices)
        {
            string inUse = d.State switch
            {
                DeviceState.InUseByMe => "You",
                DeviceState.InUseByOther => d.HolderText.Length > 0 ? d.HolderText + (d.BoundIp.Length > 0 ? $" ({d.BoundIp})" : "") : "Another client",
                DeviceState.Connecting => "Connecting…",
                _ => "No one",
            };
            yield return new[] { d.DisplayName, d.Vendor, d.Product.Trim(), $"0x{d.VendorId:x4}", $"0x{d.ProductId:x4}",
                d.Serial, d.Address, inUse, d.ComPort, d.AutoUseEnabled ? d.AutoUse : "" };
        }
    }

    private static IEnumerable<string[]> LocalRows(IEnumerable<LocalUsbNode> devices)
    {
        foreach (var n in devices)
        {
            var vendor = LocalUsb.VendorName(n.Vid);
            yield return new[] { n.Name, vendor, $"0x{n.Vid:x4}", $"0x{n.Pid:x4}", n.Serial, n.Parent?.Name ?? "", n.Port.ToString(),
                n.Interfaces, n.ComPort, n.Service, n.Problem == 0 ? "OK" : $"problem {n.Problem}", n.InstanceId };
        }
    }

    private DeviceTableWindow(string title, string[] columns, IEnumerable<string[]> rows)
    {
        Text = title;
        _kind = ReferenceEquals(columns, ServerColumns) ? "server" : ReferenceEquals(columns, UsbIpColumns) ? "usbip" : "local";
        Remembered.TryGetValue(_kind, out _layout);
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        TopMost = true;

        _grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells, BackgroundColor = SystemColors.Window,
            BorderStyle = BorderStyle.None, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithAutoHeaderText,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,       // row height follows the font, at any DPI
        };
        foreach (var col in columns) _grid.Columns.Add(col, col);
        _grid.ColumnWidthChanged += (_, _) => { if (!_settingWidths && _fitted) _userSized = true; };
        foreach (var row in rows) _grid.Rows.Add(row.Cast<object>().ToArray());
        _grid.ClearSelection();

        var close = new Button { Text = "Close", DialogResult = DialogResult.OK, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(80, 27) };
        var copy = new Button { Text = "Copy table", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(100, 27) };
        copy.Click += (_, _) =>
        {
            _grid.SelectAll();
            if (_grid.GetClipboardContent() is { } data) Clipboard.SetDataObject(data, true);
            _grid.ClearSelection();
        };
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8), WrapContents = false,
        };
        bar.Controls.Add(close); bar.Controls.Add(copy);

        // grid on top (takes the rest), button bar below (its natural height)
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(_grid, 0, 0);
        root.Controls.Add(bar, 0, 1);
        Controls.Add(root);
        AcceptButton = close; CancelButton = close;

        CaptureDesign();            // last statement: records the 96-dpi design values
    }

    /// <summary>Opens modally next to the click, fully on screen, without showing intermediate layouts.</summary>
    public void ShowNearDialog()
    {
        if (_layout != null && PlaceRemembered()) _restored = true;
        else { _layout = null; Place(initial: true); }
        HideUntilSettled();
        ShowDialog();
    }

    /// <summary>Starting size for the monitor the window opens on; refined to the table's content once it is shown.</summary>
    private void Place(bool initial)
    {
        if (_restored) return;              // the user's own spot, not the click
        var p = Dialogs.Anchor;
        var wa = Screen.FromPoint(p).WorkingArea;
        int dpi = DpiFor(p);
        if (initial)
        {
            var size = new Size(Math.Min(Px(dpi, 776), wa.Width), Math.Min(Px(dpi, 359), wa.Height));
            MinimumSize = new Size(Math.Min(Px(dpi, 436), size.Width), Math.Min(Px(dpi, 159), size.Height));
            Size = size;
        }
        int margin = Px(dpi, 24);
        Location = new Point(Math.Max(wa.Left, Math.Min(p.X - Width + margin, wa.Right - Width)),
                             Math.Max(wa.Top, Math.Min(p.Y - Height + margin, wa.Bottom - Height)));
    }

    protected override void OnLoad(EventArgs e) { base.OnLoad(e); Place(initial: false); KeepOnScreen(); }

    /// <summary>Takes the remembered position and size. False if that spot is no longer on any screen.</summary>
    private bool PlaceRemembered()
    {
        var l = _layout!;
        var at = new Point(l.Location.X + 60, l.Location.Y + 10);          // a point of the title bar
        if (!Screen.AllScreens.Any(s => s.WorkingArea.Contains(at))) return false;
        var wa = Screen.FromPoint(at).WorkingArea;
        int dpi = DpiFor(at);
        var size = new Size(Math.Min(Px(dpi, (int)Math.Round(l.LogicalSize.Width)), wa.Width),
                            Math.Min(Px(dpi, (int)Math.Round(l.LogicalSize.Height)), wa.Height));
        MinimumSize = new Size(Math.Min(Px(dpi, 436), size.Width), Math.Min(Px(dpi, 159), size.Height));
        Size = size;
        Location = l.Location;
        KeepOnScreen();
        return true;
    }

    /// <summary>Moves a restored window back inside the working area if its size made it stick out.</summary>
    private void KeepOnScreen()
    {
        if (!_restored) return;
        var wa = Screen.FromPoint(new Point(Left + Width / 2, Top + 10)).WorkingArea;
        Location = new Point(Math.Max(wa.Left, Math.Min(Left, wa.Right - Width)), Math.Max(wa.Top, Math.Min(Top, wa.Bottom - Height)));
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SaveLayout();
        base.OnFormClosing(e);
    }

    private void SaveLayout()
    {
        if (!_fitted || WindowState != FormWindowState.Normal || WindowDpi <= 0) return;
        float k = 96f / WindowDpi;
        Remembered[_kind] = new Layout(Location, new SizeF(Width * k, Height * k),
            _grid.Columns.Cast<DataGridViewColumn>().Select(c => (int)Math.Round(c.Width * k)).ToArray(), _userSized,
            _grid.SortedColumn?.Index ?? -1,
            _grid.SortOrder == SortOrder.Descending ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending);
    }

    protected override void OnShown(EventArgs e)
    {
        // Queued before the base class queues its own "settle and reveal" callback, so the window is fitted while it is
        // still hidden and appears at its final size.
        BeginInvoke(FitToContent);
        base.OnShown(e);
    }

    /// <summary>Sets every column to the width its content needs (at the current font).</summary>
    private void FitColumns()
    {
        int pad = Px(WindowDpi > 0 ? WindowDpi : 96, 6);      // the selected row is drawn bold and wider than it is measured
        foreach (DataGridViewColumn c in _grid.Columns)
            c.Width = Math.Max(c.MinimumWidth, c.GetPreferredWidth(DataGridViewAutoSizeColumnMode.AllCells, true) + pad);
    }

    protected override void OnDpiApplied()
    {
        if (!_fitted) _grid.AutoResizeColumns();
        else if (_widthsDpi > 0 && WindowDpi > 0 && WindowDpi != _widthsDpi)
        {
            _settingWidths = true;
            try
            {
                if (_userSized)     // the user dragged the columns: scale their widths with the DPI
                    foreach (DataGridViewColumn c in _grid.Columns) c.Width = (int)Math.Round(c.Width * (double)WindowDpi / _widthsDpi);
                else FitColumns();  // untouched: fit the content again at the new DPI, as text does not scale linearly
            }
            finally { _settingWidths = false; }
            _widthsDpi = WindowDpi;
        }
        _grid.AutoResizeRows();
    }

    /// <summary>
    /// Opens the window as wide/high as the table needs (in real pixels at the current DPI), capped to the monitor. Only
    /// done once; after that the base class keeps the user's size in 96-dpi units across DPI changes.
    /// </summary>
    private void FitToContent()
    {
        if (_fitted) return;
        _fitted = true;
        // Fit every column to its content once, then stop auto-sizing so the user can drag the widths (and so they can be
        // remembered). GetPreferredWidth measures now; the grid's own auto-sizing would only catch up later.
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _settingWidths = true;
        try { FitColumns(); } finally { _settingWidths = false; }
        _grid.AutoResizeRows();
        _widthsDpi = WindowDpi > 0 ? WindowDpi : 96;
        if (_restored && _layout != null)
        {
            // size and position were restored already; take over the widths and the sort order too
            _settingWidths = true;
            try
            {
                for (int i = 0; i < _grid.Columns.Count && i < _layout.ColumnWidths.Length; i++)
                    if (_layout.UserSized && _layout.ColumnWidths[i] > 0) _grid.Columns[i].Width = Px(_widthsDpi, _layout.ColumnWidths[i]);
            }
            finally { _settingWidths = false; }
            _userSized = _layout.UserSized;
            if (_layout.SortColumn >= 0 && _layout.SortColumn < _grid.Columns.Count)
                _grid.Sort(_grid.Columns[_layout.SortColumn], _layout.SortDirection);
            _grid.ClearSelection();
            return;
        }
        int want = _grid.Columns.GetColumnsWidth(DataGridViewElementStates.Visible) + SystemInformation.VerticalScrollBarWidth + 8;
        int rows = _grid.ColumnHeadersHeight + _grid.Rows.Cast<DataGridViewRow>().Sum(r => r.Height) + 8;
        var bar = Controls[0] is TableLayoutPanel t ? t.GetRowHeights()[1] : 0;
        var wa = Screen.FromControl(this).WorkingArea;
        int chromeW = Width - ClientSize.Width, chromeH = Height - ClientSize.Height;
        ClientSize = new Size(Math.Min(want, wa.Width - chromeW),
            Math.Min(Math.Max(rows + bar, MinimumSize.Height - chromeH), wa.Height - chromeH));
        Place(initial: false);
    }
}
