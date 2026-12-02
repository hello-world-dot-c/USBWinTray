namespace USBWinTray;

/// <summary>
/// Tree view of the PC's local USB hubs and devices (optional) and the VirtualHere servers and devices, mirroring the
/// original VirtualHere client window, with a log of everything that changed in the lower third. Built on
/// <see cref="DpiForm"/>: everything is designed in 96-dpi pixels and the base class re-scales the controls and sizes the
/// window when it opens and whenever it moves to a monitor with another DPI. Only what WinForms cannot scale itself (the
/// tree's image list and row height, the log's last column) is handled here.
/// </summary>
public sealed class ManagerForm : DpiForm
{
    private readonly Controller _c;
    private readonly TreeView _tree = new()
    {
        Dock = DockStyle.Fill, ShowLines = true, ShowRootLines = true, HideSelection = false, FullRowSelect = false,
        BorderStyle = BorderStyle.None, Margin = Padding.Empty,
    };
    private readonly ListView _log = new()
    {
        View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.FixedSingle,
    };
    private readonly Panel _body = new();
    private readonly Splitter _splitter = new() { MinSize = 40, MinExtra = 80 };
    // The log's share of the body height. Kept as a share so it survives window resizing and DPI changes; the user
    // changes it by dragging the splitter. In memory only, like the log.
    private double _logShare = 1.0 / 3;
    private bool _placingLog;
    private readonly ImageList _images = new() { ColorDepth = ColorDepth.Depth32Bit };
    private readonly ContextMenuStrip _ctx = new();
    private readonly ContextMenuStrip _logMenu = new();
    private readonly StatusStrip _status = new() { SizingGrip = true };
    private readonly ToolStripStatusLabel _statusLabel = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 3500 };
    private string _statusBase = "";
    private bool _forceClose;
    private int _treeDpi;
    private bool _rebuilding, _rebuildAgain;
    // Nodes the user collapsed by hand (by node name). Everything else is shown expanded, including servers and devices
    // that appear later, so a server that had no devices does not come back as a collapsed "+" node. Kept in memory
    // only: it lives as long as the app runs and is not saved across restarts.
    private readonly HashSet<string> _collapsedByUser = new();

    // "Local PC" (the local USB tree) behaves the other way round: collapsed unless the user expanded it by hand.
    private const string LocalRootName = "local";
    private readonly HashSet<string> _expandedByUser = new();
    private sealed class LocalPcMarker { }

    public ManagerForm(Controller c)
    {
        _c = c;
        if (c.Settings.ManagerWindow is { } saved) _logShare = Math.Clamp(saved.LogShare, 0.1, 0.8);
        Text = "Device Manager";
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.Manual;

        _tree.ImageList = _images;
        // WinForms may rescale ItemHeight when the handle is created. Only the row height is re-set there: rebuilding
        // nodes or swapping the image list inside HandleCreated made the tree show its root twice.
        _tree.HandleCreated += (_, _) => SetRowHeight();
        _tree.AfterCollapse += (_, e) =>
        {
            if (_rebuilding || e.Node == null) return;
            if (e.Node.Name == LocalRootName) _expandedByUser.Remove(e.Node.Name); else _collapsedByUser.Add(e.Node.Name);
        };
        _tree.AfterExpand += (_, e) =>
        {
            if (_rebuilding || e.Node == null) return;
            if (e.Node.Name == LocalRootName) _expandedByUser.Add(e.Node.Name); else _collapsedByUser.Remove(e.Node.Name);
        };
        _tree.NodeMouseDoubleClick += async (_, e) =>
        {
            if (e.Node?.Tag is UsbDevice d) { e.Node.Expand(); await _c.ToggleDeviceAsync(d); }
        };
        _tree.NodeMouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            _tree.SelectedNode = e.Node;
            _ctx.Items.Clear();
            switch (e.Node?.Tag)
            {
                case UsbDevice d: _ctx.Items.AddRange(Menus.Device(_c, d)); break;
                case UsbServer s: _ctx.Items.AddRange(Menus.Server(_c, s)); break;
                case LocalUsbNode n: _ctx.Items.AddRange(Menus.LocalDevice(_c, n)); break;
                case LocalPcMarker: _ctx.Items.AddRange(Menus.LocalPc(_c, () => _ = _c.RefreshLocalAsync(), () => _c.LocalRoots)); break;
                default: _ctx.Items.AddRange(Menus.Tools(_c)); break;
            }
            _ctx.Show(Cursor.Position);
        };
        _tree.KeyDown += async (_, e) =>
        {
            if (e.KeyCode is Keys.Enter or Keys.Space && _tree.SelectedNode?.Tag is UsbDevice d)
            { await _c.ToggleDeviceAsync(d); e.Handled = true; e.SuppressKeyPress = true; }
        };

        // ---- the device log (lower third) ----------------------------------------------------------------------
        _log.Columns.Add("Time", 70);
        _log.Columns.Add("Device log", 400);
        _log.ClientSizeChanged += (_, _) => { FitLogColumns(); ScrollLogToNewest(); };
        _log.MouseDoubleClick += (_, e) =>
        {
            if (_log.GetItemAt(e.X, e.Y)?.Tag is LogEntry entry) NavigateTo(entry);
        };
        _log.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _log.SelectedItems.Count > 0 && _log.SelectedItems[0].Tag is LogEntry entry) { NavigateTo(entry); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.C) { CopyLogSelection(); e.Handled = true; }
        };
        // hovering the time of a line shows its full date and time
        _log.MouseMove += (_, e) =>
        {
            var hit = _log.HitTest(e.Location);
            if (hit.Item?.Tag is LogEntry entry && hit.SubItem == hit.Item.SubItems[0])
            {
                if (!ReferenceEquals(_tipEntry, entry))
                {
                    _tipEntry = entry;
                    int dpi = DpiFor(PointToScreen(e.Location));
                    _logTip.Show(entry.Time.ToString("d") + " " + entry.Time.ToString("T"), _log, e.X + Px(dpi, 12), e.Y + Px(dpi, 18), 8000);
                }
            }
            else HideLogTip();
        };
        _log.MouseLeave += (_, _) => HideLogTip();
        _log.ContextMenuStrip = _logMenu;
        _logMenu.Opening += (_, e) =>
        {
            _logMenu.Items.Clear();
            var entry = _log.SelectedItems.Count > 0 ? _log.SelectedItems[0].Tag as LogEntry : null;
            var show = new ToolStripMenuItem("Show in tree") { Enabled = entry != null && FindNode(entry.Node) != null, Font = new Font(_logMenu.Font, FontStyle.Bold) };
            show.Click += (_, _) => { if (entry != null) NavigateTo(entry); };
            var copy = new ToolStripMenuItem("Copy") { Enabled = _log.SelectedItems.Count > 0 };
            copy.Click += (_, _) => CopyLogSelection();
            var clear = new ToolStripMenuItem("Clear log") { Enabled = _log.Items.Count > 0 };
            clear.Click += (_, _) => _c.DeviceLog.Clear();
            _logMenu.Items.AddRange(new ToolStripItem[] { show, copy, new ToolStripSeparator(), clear });
        };
        foreach (var entry in _c.DeviceLog.Entries) AddLogLine(entry);
        _c.DeviceLog.Added += AddLogLine;
        _c.DeviceLog.Cleared += OnLogCleared;

        // tree on top, log below (a third of the height at first); the splitter between them resizes the log
        _log.Dock = DockStyle.Bottom;
        _log.Height = 180;
        _log.Margin = Padding.Empty;
        _splitter.Dock = DockStyle.Bottom;
        _splitter.Height = 6;
        _splitter.SplitterMoved += (_, _) => { if (!_placingLog) { _logShare = LogShare(); SaveLayout(); } };
        ResizeEnd += (_, _) => SaveLayout();                 // after the user has moved or resized the window
        Resize += (_, _) => { if (WindowState != _lastState) { _lastState = WindowState; SaveLayout(); } };      // maximized or restored
        _body.Dock = DockStyle.Fill;
        _body.Margin = Padding.Empty;
        _body.Resize += (_, _) => PlaceLog();       // the log keeps its share of the height when the window is resized
        _body.Controls.Add(_tree);                  // z-order: the log docks first, then the splitter, the tree fills the rest
        _body.Controls.Add(_splitter);
        _body.Controls.Add(_log);

        _status.Items.Add(_statusLabel);
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); _statusLabel.Text = _statusBase; };
        Controls.Add(_body);
        Controls.Add(_status);

        _c.Changed += Rebuild;
        _c.LocalChanged += Rebuild;
        _c.LocalUsbSettingChanged += Rebuild;
        Rebuild();
        CaptureDesign();            // last statement: records the 96-dpi design values
    }

    // ---- placement ---------------------------------------------------------------------------------------------

    /// <summary>Size for the monitor the window opens on, bottom-right corner just past the click, fully on screen.</summary>
    private void Place()
    {
        var p = Dialogs.Anchor;
        var wa = Screen.FromPoint(p).WorkingArea;
        int dpi = DpiFor(p);                                  // the target monitor's DPI before the window exists
        var size = new Size(Math.Min(Px(dpi, 476), wa.Width), Math.Min(Px(dpi, 600), wa.Height));
        MinimumSize = new Size(Math.Min(Px(dpi, 336), size.Width), Math.Min(Px(dpi, 360), size.Height));
        Size = size;
        int margin = Px(dpi, 24);
        Location = new Point(Math.Max(wa.Left, Math.Min(p.X - size.Width + margin, wa.Right - size.Width)),
                             Math.Max(wa.Top, Math.Min(p.Y - size.Height + margin, wa.Bottom - size.Height)));
    }

    protected override void OnLoad(EventArgs e) { base.OnLoad(e); if (!(_restoredLayout && TryPlaceRemembered())) Place(); }

    private bool _placedOnce;

    /// <summary>True if a part of the title bar is on a screen, i.e. the window can still be grabbed and moved.</summary>
    private bool TitleBarOnScreen()
    {
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;     // a minimized window reports -32000
        var bar = new Rectangle(b.Left, b.Top, Math.Max(1, b.Width), Math.Max(1, Math.Min(b.Height, 40)));
        return Screen.AllScreens.Any(s => { var r = Rectangle.Intersect(s.WorkingArea, bar); return r.Width >= 60 && r.Height >= 10; });
    }

    private bool _restoredLayout;
    private FormWindowState _lastState = FormWindowState.Normal;

    /// <summary>
    /// Takes the position, size and maximized state saved by an earlier run. False (so the default placement is used) if there is
    /// none, or if the saved spot would not be visible any more because the monitors changed. A window that is still mostly on a
    /// screen is moved fully inside that screen, and one that is too big for it is shrunk.
    /// </summary>
    private bool TryPlaceRemembered()
    {
        var l = _c.Settings.ManagerWindow;
        if (l == null || l.Width < 100 || l.Height < 100 || l.Width > 20000 || l.Height > 20000) return false;
        var at = new Point(l.X + Px(96, 60), l.Y + Px(96, 10));                     // a point of the title bar
        if (!Screen.AllScreens.Any(s => s.WorkingArea.Contains(at))) return false;
        var wa = Screen.FromPoint(at).WorkingArea;
        int dpi = Icons.DpiAt(at);                                                   // the DPI of the monitor it will be on now
        var size = new Size(Math.Min(Px(dpi, (int)Math.Round(l.Width)), wa.Width), Math.Min(Px(dpi, (int)Math.Round(l.Height)), wa.Height));
        var shown = Rectangle.Intersect(new Rectangle(l.X, l.Y, size.Width, size.Height), wa);
        if ((long)shown.Width * shown.Height * 2 < (long)size.Width * size.Height) return false;     // less than half of it would be visible
        MinimumSize = new Size(Math.Min(Px(dpi, 336), size.Width), Math.Min(Px(dpi, 360), size.Height));
        Size = size;
        Location = new Point(Math.Max(wa.Left, Math.Min(l.X, wa.Right - size.Width)), Math.Max(wa.Top, Math.Min(l.Y, wa.Bottom - size.Height)));
        return true;
    }

    /// <summary>Remembers position, size, divider and maximized state for the next start of the program.</summary>
    private void SaveLayout()
    {
        if (!_placedOnce || !IsHandleCreated || WindowDpi <= 0 || WindowState == FormWindowState.Minimized && !Visible) return;
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        double k = 96.0 / WindowDpi;
        var now = new ManagerLayout
        {
            X = b.X, Y = b.Y, Width = Math.Round(b.Width * k, 1), Height = Math.Round(b.Height * k, 1),
            LogShare = Math.Round(_logShare, 4), Maximized = WindowState == FormWindowState.Maximized,
        };
        var old = _c.Settings.ManagerWindow;
        if (old != null && old.X == now.X && old.Y == now.Y && old.Width == now.Width && old.Height == now.Height
            && old.LogShare == now.LogShare && old.Maximized == now.Maximized) return;
        _c.Settings.ManagerWindow = now;
        _c.Settings.Save();
    }

    public void ShowAndActivate()
    {
        Rebuild();
        // a rescan on every opening (about 25 ms) keeps the local tree right even if a change notification was missed
        if (_c.Settings.ShowLocalUsb && !Visible) _ = _c.RefreshLocalAsync();
        if (!Visible)
        {
            // Position and size are placed near the click only the first time. After that the window comes back where the
            // user left it (it is hidden, not destroyed, when closed), unless that spot is no longer on any screen.
            if (!_placedOnce) { _restoredLayout = TryPlaceRemembered(); if (!_restoredLayout) Place(); }
            else if (!TitleBarOnScreen()) { _restoredLayout = false; Place(); }
            _placedOnce = true;
            HideUntilSettled();
            Show();
            if (_restoredLayout && _c.Settings.ManagerWindow is { Maximized: true }) WindowState = FormWindowState.Maximized;
        }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        _ = _c.RefreshAsync();
    }

    public void ForceClose() { _forceClose = true; Close(); }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SaveLayout();
        if (!_forceClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
        _c.Changed -= Rebuild;
        _c.LocalChanged -= Rebuild;
        _c.LocalUsbSettingChanged -= Rebuild;
        _c.DeviceLog.Added -= AddLogLine;
        _c.DeviceLog.Cleared -= OnLogCleared;
        base.OnFormClosing(e);
    }

    // ---- DPI-dependent metrics ---------------------------------------------------------------------------------

    protected override void OnDpiApplied() { ApplyTreeMetrics(); FitLogColumns(); PlaceLog(); }

    protected override void OnShown(EventArgs e) { base.OnShown(e); ApplyTreeMetrics(); FitLogColumns(); PlaceLog(); ScrollLogToNewest(); }

    private int BodyHeight => _body.ClientSize.Height - _splitter.Height;

    private double LogShare() => BodyHeight > 0 ? (double)_log.Height / BodyHeight : _logShare;

    /// <summary>Sets the log's height from its remembered share of the body, within the splitter's limits.</summary>
    private void PlaceLog()
    {
        if (_placingLog || BodyHeight <= 0) return;
        int dpi = WindowDpi > 0 ? WindowDpi : Icons.DpiAt(Dialogs.Anchor);
        _splitter.MinSize = Px(dpi, 40);                      // the splitter's limits are plain pixels: scale them
        _splitter.MinExtra = Px(dpi, 80);
        int height = (int)Math.Round(BodyHeight * _logShare);
        height = Math.Max(_splitter.MinSize, Math.Min(height, BodyHeight - _splitter.MinExtra));
        if (height == _log.Height) return;
        _placingLog = true;
        try { _log.Height = height; }
        finally { _placingLog = false; }
    }

    /// <summary>
    /// Row height and the indent between tree levels, in 96-dpi design pixels scaled to the window's DPI. The indent
    /// decides how long the dotted connector lines are; left alone it kept a fixed pixel value, so the lines looked long on
    /// a 100% monitor and short on a high-DPI one.
    /// </summary>
    private void SetRowHeight()
    {
        int dpi = WindowDpi > 0 ? WindowDpi : Icons.DpiAt(Dialogs.Anchor);
        int row = Px(dpi, 20), indent = Px(dpi, 18);
        if (_tree.ItemHeight != row) _tree.ItemHeight = row;
        if (_tree.Indent != indent) _tree.Indent = indent;
    }

    /// <summary>Image list size and row height follow the window's DPI; the images are redrawn only when it changed.</summary>
    private void ApplyTreeMetrics()
    {
        int dpi = WindowDpi > 0 ? WindowDpi : Icons.DpiAt(Dialogs.Anchor);
        SetRowHeight();
        if (dpi == _treeDpi) return;
        _treeDpi = dpi;
        Icons.RefreshDpi(dpi);                                // bitmaps are drawn for this DPI
        _images.Images.Clear();
        _images.ImageSize = new Size(Px(dpi, 16), Px(dpi, 16));
        Rebuild();
    }

    /// <summary>The event column takes whatever width the time column leaves, so there is never a horizontal scroll bar.</summary>
    private void FitLogColumns()
    {
        if (_log.Columns.Count < 2) return;
        int dpi = WindowDpi > 0 ? WindowDpi : Icons.DpiAt(Dialogs.Anchor);
        int width = Math.Max(Px(dpi, 120), _log.ClientSize.Width - _log.Columns[0].Width);
        if (_log.Columns[1].Width != width) _log.Columns[1].Width = width;
    }

    // ---- the device log ----------------------------------------------------------------------------------------

    private void AddLogLine(LogEntry entry)
    {
        // keep following the newest line, unless the user has scrolled up to read older ones
        bool follow = _log.Items.Count == 0 || _log.Items[^1].Bounds.Top < _log.ClientSize.Height + 2;
        var item = NewLogItem(entry);
        _log.Items.Add(item);
        while (_log.Items.Count > DeviceLog.MaxEntries) _log.Items.RemoveAt(0);
        if (follow) item.EnsureVisible();
    }

    private static ListViewItem NewLogItem(LogEntry entry)
    {
        var item = new ListViewItem(new[] { entry.Time.ToString("HH:mm:ss"), entry.Text }) { Tag = entry };
        if (entry.Gone) item.ForeColor = SystemColors.GrayText;
        return item;
    }

    private void OnLogCleared() => _log.Items.Clear();

    /// <summary>
    /// After the log changed size the list keeps its old scroll offset and can come up blank or half empty. Filling it again
    /// (the log holds a few hundred lines at most) starts it from a clean scroll position, then it shows the newest line.
    /// </summary>
    private void ScrollLogToNewest()
    {
        // BeginInvoke needs the form's handle; the list's own handle is created while the form's may not exist yet
        if (_scrollPending || !IsHandleCreated || !_log.IsHandleCreated) return;
        _scrollPending = true;
        BeginInvoke(() =>                      // after the list has taken its new size
        {
            _scrollPending = false;
            if (IsDisposed || !_log.IsHandleCreated) return;
            var lines = _c.DeviceLog.Entries;
            var selected = _log.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).ToHashSet();
            _log.BeginUpdate();
            try
            {
                _log.Items.Clear();
                foreach (var entry in lines)
                {
                    var item = NewLogItem(entry);
                    item.Selected = selected.Contains(entry);
                    _log.Items.Add(item);
                }
            }
            finally { _log.EndUpdate(); }
            if (_log.Items.Count > 0) _log.Items[^1].EnsureVisible();
        });
    }
    private bool _scrollPending;

    private readonly ToolTip _logTip = new();
    private LogEntry? _tipEntry;

    private void HideLogTip()
    {
        if (_tipEntry == null) return;
        _tipEntry = null;
        _logTip.Hide(_log);
    }

    private void CopyLogSelection()
    {
        var lines = _log.SelectedItems.Cast<ListViewItem>().Select(i => $"{i.SubItems[0].Text}  {i.SubItems[1].Text}").ToList();
        if (lines.Count > 0) Clipboard.SetText(string.Join(Environment.NewLine, lines));
    }

    private TreeNode? FindNode(string? name) =>
        string.IsNullOrEmpty(name) ? null : _tree.Nodes.Find(name, true).FirstOrDefault();

    /// <summary>Selects the tree item a log line is about, opening the branches above it. False if it is not in the tree (any more).</summary>
    private bool NavigateTo(LogEntry entry)
    {
        var node = FindNode(entry.Node);
        if (node == null)
        {
            FlashStatus(entry.Gone ? "That item is gone and not in the tree any more" : "That item is not in the tree (is the local USB view switched on?)");
            return false;
        }
        node.EnsureVisible();
        _tree.SelectedNode = node;
        _tree.Focus();
        return true;
    }

    private void FlashStatus(string text)
    {
        _statusLabel.Text = text;
        _statusTimer.Stop(); _statusTimer.Start();
    }

    // ---- content -----------------------------------------------------------------------------------------------

    private int ImageIndex(string key, Func<Bitmap> make)
    {
        if (!_images.Images.ContainsKey(key)) _images.Images.Add(key, make());
        return _images.Images.IndexOfKey(key);
    }

    private void Rebuild()
    {
        // Adding the first node can create the tree's handle, which re-applies the tree metrics and so asks for another
        // rebuild while this one is still running: do it afterwards instead of nesting (that produced duplicate roots).
        if (_rebuilding) { _rebuildAgain = true; return; }
        _rebuilding = true;
        try { RebuildCore(); }
        finally { _rebuilding = false; }
        if (_rebuildAgain) { _rebuildAgain = false; Rebuild(); }
    }

    private void RebuildCore()
    {
        var selected = _tree.SelectedNode?.Name;

        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        var usbIdx = ImageIndex("usb", () => Icons.Glyph(((char)0xE88E).ToString(), Color.FromArgb(0, 102, 153)));
        var root = new TreeNode("USB Servers", usbIdx, usbIdx) { Name = "root" };
        var st = _c.State;
        {
            foreach (var s in st.Servers)
            {
                int si = ImageIndex("srv" + s.Connected, () => Icons.Server(s.Connected));
                var sn = new TreeNode(s.Title + (s.Connected ? "" : " (not connected)"), si, si)
                {
                    Name = "s:" + s.Serial, Tag = s,
                    ToolTipText = s.IsUsbIp ? $"USB/IP server {s.Host}:{s.Port}" + (s.ErrorText.Length > 0 ? " – " + s.ErrorText : "") : "",
                };
                foreach (var d in s.Devices)
                {
                    var bmp = Icons.Device(d);
                    int di = ImageIndex($"d{Icons.GlyphFor(d)}{(int)d.State}", () => bmp);
                    var text = d.DisplayName;
                    if (!string.IsNullOrEmpty(d.ComPort)) text += $" ({d.ComPort})";
                    if (d.State == DeviceState.InUseByOther) text += $" ({d.InUseByText})";
                    if (d.AutoUseEnabled) text += " ★";
                    var dn = new TreeNode(text, di, di)
                    {
                        Name = "d:" + d.Address, Tag = d,
                        ToolTipText = d.IsUsbIp ? $"{d.VendorId:X4}:{d.ProductId:X4}  bus ID {d.BusId}" : "",
                    };
                    if (d.InUseByMe) dn.NodeFont = new Font(Font, FontStyle.Bold);
                    sn.Nodes.Add(dn);
                }
                root.Nodes.Add(sn);
            }
        }
        // "Local PC" is the first entry, above the servers
        TreeNode? localRoot = null;
        if (_c.Settings.ShowLocalUsb)
        {
            int pc = ImageIndex("lpc", () => Icons.LocalPc());
            localRoot = new TreeNode("Local PC", pc, pc) { Name = LocalRootName, Tag = new LocalPcMarker() };
            foreach (var hub in _c.LocalRoots) AddLocal(localRoot, hub);
            _tree.Nodes.Add(localRoot);
        }
        _tree.Nodes.Add(root);

        foreach (var n in Flatten(root))
            if (!_collapsedByUser.Contains(n.Name)) n.Expand();
        if (localRoot != null)
        {
            // below "Local PC" everything is open by default (one click on Local PC shows all), unless collapsed by hand
            foreach (var n in Flatten(localRoot).Skip(1))
                if (!_collapsedByUser.Contains(n.Name)) n.Expand();
            if (_expandedByUser.Contains(LocalRootName)) localRoot.Expand();
        }
        if (selected != null && _tree.Nodes.Find(selected, true).FirstOrDefault() is { } sel) _tree.SelectedNode = sel;
        else _tree.SelectedNode = root;
        _tree.EndUpdate();

        _statusBase = (st.Servers.Count == 0
                ? (_c.Error ?? "No servers yet: add one under Tools → Specify servers…")
                : $"{st.Servers.Count(s => s.Connected)} server(s) connected, {st.InUseCount} device(s) in use")
            + (localRoot != null ? $"; {CountLocal(_c.LocalRoots)} local USB device(s)" : "");
        if (!_statusTimer.Enabled) _statusLabel.Text = _statusBase;
    }

    // ---- the local USB tree ------------------------------------------------------------------------------------

    private void AddLocal(TreeNode parent, LocalUsbNode n)
    {
        int idx = ImageIndex("l" + Icons.LocalGlyph(n), () => Icons.LocalDevice(n));
        var node = new TreeNode(n.Title, idx, idx) { Name = "u:" + n.InstanceId, Tag = n, ToolTipText = n.VidPid };
        foreach (var c in n.Children) AddLocal(node, c);
        parent.Nodes.Add(node);
    }

    private static int CountLocal(IEnumerable<LocalUsbNode> nodes) =>
        nodes.Sum(n => (n.Kind == LocalKind.Device ? 1 : 0) + CountLocal(n.Children));

    private static IEnumerable<TreeNode> Flatten(TreeNode n)
    {
        yield return n;
        foreach (TreeNode c in n.Nodes) foreach (var x in Flatten(c)) yield return x;
    }
}
