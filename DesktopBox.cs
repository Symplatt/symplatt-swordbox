using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SwordBox;

public sealed class DesktopBox : Form
{
    private const int ResizeBorder = 7, CornerSpan = 20;
    private const int FileIconInset = 10;
    private static readonly Color Surface = Color.FromArgb(14, 14, 14);
    private static readonly Color Table = Color.FromArgb(20, 20, 20);
    private static readonly Color Muted = Color.FromArgb(195, 199, 204);
    public Box Box { get; }
    private readonly FileGrid grid = new();
    public DataGridView Files => grid;
    private readonly ContextMenuStrip fileMenu = new();
    private ContextMenuStrip? boxMenu;
    private ContextMenuStrip? fieldMenu;
    private FolderDropTarget? folderDrop;
    private const string TimestampFormat = "yyyy/MM/dd HH:mm:ss";
    private readonly DesktopManager manager;
    private readonly Panel header = new() { Dock = DockStyle.Top, Height = 42 };
    private readonly Label title = new() { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TextBox titleInput = new() { Visible = false, MaxLength = 40, AccessibleName = "收纳盒名称", BorderStyle = BorderStyle.None, BackColor = Color.FromArgb(46, 46, 46), ForeColor = Color.White };
    private bool editingTitle;
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 26, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(17, 0, 0, 0) };
    private readonly Label empty = new() { Text = "拖入桌面文件，或点击 + 新建", AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, BackColor = Table };
    private readonly Panel content = new() { Dock = DockStyle.Fill, Padding = new Padding(10, 0, 10, 0) };
    private readonly GlyphButton add, menuButton, closeButton;
    private List<DesktopFile> displayed = new();
    internal IReadOnlyList<DesktopFile> DisplayedFiles => displayed;
    private Native.Point down;
    private Native.Rect original;
    private Control? pointerOwner;
    private BoxEdge resizing;
    private readonly Timer pointerTimer = new() { Interval = 16 };
    private ResizeOutline? resizeOutline;
    private Rectangle resizeBounds;
    public int BoxOpacity => Math.Clamp(manager.CurrentOpacity, Configuration.MinimumOpacity, 100);
    public bool Attached => IsHandleCreated && Native.IsDesktopBox(Handle);
    public int MoveCount { get; private set; }
    public int MenuCount { get; private set; }
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; if (manager?.Verification != true) cp.ExStyle = (cp.ExStyle | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW; return cp; }
    }
    public DesktopBox(DesktopManager manager, Box box)
    {
        this.manager = manager; Box = box;
        Text = Program.Product + " · " + box.Name;
        ShowInTaskbar = manager.Verification; FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Microsoft YaHei UI", 9f);
        BackColor = Surface; ForeColor = Color.WhiteSmoke;
        Padding = new Padding(ResizeBorder); MinimumSize = new Size(320, 220);
        Width = Math.Clamp((int)box.Width, MinimumSize.Width, Math.Max(MinimumSize.Width, SystemInformation.VirtualScreen.Width));
        Height = Math.Clamp((int)box.Height, MinimumSize.Height, Math.Max(MinimumSize.Height, SystemInformation.VirtualScreen.Height));
        Bounds = new Rectangle(ClampLocation((int)box.X, (int)box.Y, Width, Height), Size);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        title.Font = new Font(Font.FontFamily, 10f, FontStyle.Bold); title.Text = box.Name;
        title.Location = new Point(16, 0);
        title.Height = Math.Max(42, title.Font.Height + 6);
        header.Height = title.Height + Math.Max(8, title.Font.Height / 3);
        add = new GlyphButton(Glyph.Add) { AccessibleName = "新建" };
        menuButton = new GlyphButton(Glyph.Gear) { AccessibleName = "收纳盒菜单" };
        closeButton = new GlyphButton(Glyph.Close) { AccessibleName = "关闭收纳盒并恢复文件图标" };
        add.Click += (_, _) => newMenu.Show(add, new Point(0, add.Height));
        menuButton.Click += (_, _) => OpenMenu();
        closeButton.Click += (_, _) => manager.CloseBox(this);
        titleInput.Font = title.Font;
        titleInput.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Enter or Keys.Escape)) return;
            e.SuppressKeyPress = true;
            FinishRename(e.KeyCode == Keys.Enter);
        };
        titleInput.LostFocus += (_, _) => FinishRename(true);
        header.Controls.Add(titleInput);
        header.Controls.Add(title); header.Controls.Add(add); header.Controls.Add(menuButton); header.Controls.Add(closeButton);
        foreach (var control in new Control[] { header, title })
        {
            control.MouseDown += StartMove; control.MouseMove += MovePointer; control.MouseUp += StopPointer;
        }
        status.Font = new Font(Font.FontFamily, 8f); status.ForeColor = Muted;
        status.Height = Math.Max(status.Height, status.Font.Height + 6);
        MouseDown += (_, e) =>
        {
            var edge = ResizeEdge(e.Location);
            if (e.Button == MouseButtons.Left && edge != BoxEdge.None) BeginPointer(this, edge);
        };
        MouseMove += (_, e) =>
        {
            if (resizing != BoxEdge.None) return;
            Cursor = ResizeEdge(e.Location) switch
            {
                BoxEdge.Left or BoxEdge.Right => Cursors.SizeWE,
                BoxEdge.Top or BoxEdge.Bottom => Cursors.SizeNS,
                (BoxEdge.Left | BoxEdge.Top) or (BoxEdge.Right | BoxEdge.Bottom) => Cursors.SizeNWSE,
                (BoxEdge.Right | BoxEdge.Top) or (BoxEdge.Left | BoxEdge.Bottom) => Cursors.SizeNESW,
                _ => Cursors.Default
            };
        };
        MouseLeave += (_, _) => { if (resizing == BoxEdge.None) Cursor = Cursors.Default; };
        MouseUp += StopPointer;
        // Non-activating desktop windows may stop receiving mouse messages as
        // soon as the cursor crosses the title bar or the resize border.
        pointerTimer.Tick += (_, _) =>
        {
            if (Native.IsKeyHeld((int)Keys.Escape)) { FinishPointer(false); return; }
            UpdatePointer();
            if (!Native.IsKeyHeld((int)Keys.LButton)) FinishPointer(true);
        };
        ConfigureGrid();
        newMenu.Items.Add("文件夹", null, (_, _) => CreateItem("新建文件夹", directory: true));
        newMenu.Items.Add("文本文档", null, (_, _) => CreateItem("新建文本文档.txt"));
        newMenu.Items.Add("Markdown 文件", null, (_, _) => CreateItem("新建 Markdown 文件.md"));
        newMenu.Items.Add("空白文件", null, (_, _) => CreateItem("新建文件"));
        empty.ContextMenuStrip = content.ContextMenuStrip = newMenu;
        Files.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && Files.HitTest(e.X, e.Y).Type == DataGridViewHitTestType.None)
                newMenu.Show(Files, e.Location);
        };
        content.Controls.Add(Files); content.Controls.Add(empty); empty.BringToFront();
        Controls.Add(content); Controls.Add(status); Controls.Add(header);
        Resize += (_, _) =>
        {
            UpdateRegion();
            int buttonTop = (title.Height - 32) / 2;
            add.SetBounds(ClientSize.Width - 116, buttonTop, 32, 32);
            menuButton.SetBounds(ClientSize.Width - 80, buttonTop, 32, 32);
            closeButton.SetBounds(ClientSize.Width - 44, buttonTop, 32, 32);
            title.Width = Math.Max(80, ClientSize.Width - 148);
            titleInput.SetBounds(title.Left + 3, (title.Height - titleInput.PreferredHeight) / 2,
                title.Width - 6, titleInput.PreferredHeight);
            empty.Bounds = new Rectangle(12, 40, Math.Max(20, content.ClientSize.Width - 24), Math.Max(24, content.ClientSize.Height - 48));
        };
        Load += (_, _) => { OnResize(EventArgs.Empty); RefreshFiles(true); };
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.WindowsShutDown) manager.Stop();
            else if (!manager.Stopping && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; manager.CloseBox(this); }
        };
        foreach (var target in new Control[] { this, grid, content, empty, status, header, title, add, menuButton, closeButton })
        {
            target.AllowDrop = true;
            target.DragEnter += (_, e) => HandleDrag(e, false);
            target.DragOver += (_, e) => HandleDrag(e, false);
            target.DragLeave += (_, _) => ClearDropTarget();
            target.DragDrop += (_, e) => HandleDrag(e, true);
        }
        grid.RowPostPaint += (_, e) =>
        {
            if (folderDrop == null || grid.Rows[e.RowIndex].Tag != folderDrop.Folder) return;
            var bounds = e.RowBounds;
            bounds.Inflate(-1, -1);
            using var pen = new Pen(Color.FromArgb(116, 169, 229), 2);
            e.Graphics.DrawRectangle(pen, bounds);
        };
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.F5) RefreshFiles(true); };
        if (manager.Verification) ApplyOpacity();
        Disposed += (_, _) => { folderDrop?.Dispose(); pointerTimer.Dispose(); resizeOutline?.Dispose(); newMenu.Dispose(); fileMenu.Dispose(); boxMenu?.Dispose(); fieldMenu?.Dispose(); };
    }

    private void ClearDropTarget()
    {
        if (folderDrop == null) return;
        var previous = folderDrop;
        folderDrop = null;
        previous.Dispose();
        grid.Invalidate();
    }

    private void HandleDrag(DragEventArgs e, bool drop)
    {
        e.Effect = DragDropEffects.None;
        try
        {
            if (e.Data?.GetDataPresent(DataFormats.FileDrop) != true) return;
            var point = grid.PointToClient(new Point(e.X, e.Y));
            int row = grid.ClientRectangle.Contains(point) ? grid.HitTest(point.X, point.Y).RowIndex : -1;
            var folder = row >= 0 && grid.Rows[row].Tag is DesktopFile { IsFolder: true } file ? file : null;
            // A refresh can move a different folder under the pointer. A drop
            // may only go to the folder highlighted by the last DragOver.
            if (folderDrop?.Folder != folder)
            {
                ClearDropTarget();
                if (drop) return;
                if (folder != null)
                {
                    manager.Store.RequireCurrent(Box, folder);
                    folderDrop = new FolderDropTarget(folder, e.Data);
                    grid.InvalidateRow(row);
                }
            }
            if (folderDrop is { } target)
            {
                target.Over(e);
                if (drop)
                {
                    manager.Store.RequireCurrent(Box, target.Folder);
                    target.Drop(e);
                }
                return;
            }
            e.Effect = DesktopDropEffect(e);
            if (drop && e.Effect != DragDropEffects.None && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
                Collect(paths.Select(path => (path, (string?)null)));
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            ClearDropTarget();
            e.Effect = DragDropEffects.None;
            if (drop) manager.Error(ex.Message);
        }
        finally { if (drop) ClearDropTarget(); }
    }
    private static DragDropEffects DesktopDropEffect(DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) != true) return DragDropEffects.None;
        if ((e.AllowedEffect & DragDropEffects.Link) != 0) return DragDropEffects.Link;
        return e.AllowedEffect & DragDropEffects.Copy;
    }
    private void ConfigureGrid()
    {
        Files.Dock = DockStyle.Fill; Files.BackgroundColor = Table; Files.BorderStyle = BorderStyle.None;
        Files.RowHeadersVisible = false; Files.AutoGenerateColumns = false;
        Files.AllowUserToAddRows = false; Files.AllowUserToDeleteRows = false; Files.ReadOnly = true;
        Files.AllowUserToResizeRows = false; Files.AllowUserToOrderColumns = false;
        Files.SelectionMode = DataGridViewSelectionMode.FullRowSelect; Files.MultiSelect = true;
        Files.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        Files.GridColor = Color.FromArgb(50, 50, 50);
        Files.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None; Files.EnableHeadersVisualStyles = false;
        Files.ColumnHeadersHeight = Math.Max(34, Font.Height + 8); Files.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        Files.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(36, 36, 36), ForeColor = Muted, Font = new Font(Font.FontFamily, 8.5f), Padding = new Padding(7, 0, 0, 0), SelectionBackColor = Color.FromArgb(36, 36, 36), SelectionForeColor = ForeColor };
        Files.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Table, ForeColor = ForeColor, SelectionBackColor = Color.FromArgb(47, 64, 85), SelectionForeColor = ForeColor, Padding = new Padding(7, 8, 7, 8), WrapMode = DataGridViewTriState.True };
        Files.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        Files.RowTemplate.MinimumHeight = 36;
        Files.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Name", HeaderText = "名称", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            MinimumWidth = 251, SortMode = DataGridViewColumnSortMode.Programmatic,
            DefaultCellStyle = new DataGridViewCellStyle { Padding = new Padding(Math.Max(39,
                FileIconInset + SystemInformation.SmallIconSize.Width + 6), 8, 7, 8) }
        });
        Files.Columns["Name"]!.HeaderCell.Style.Padding = new Padding(FileIconInset - 4, 0, 0, 0);
        Files.CellPainting += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != 0 || Files.Rows[e.RowIndex].Tag is not DesktopFile { Icon: Image icon }) return;
            e.Paint(e.ClipBounds, e.PaintParts);
            var graphics = e.Graphics!;
            var state = graphics.Save();
            graphics.SetClip(Rectangle.Intersect(e.ClipBounds, e.CellBounds));
            graphics.DrawImage(icon, e.CellBounds.Left + FileIconInset, e.CellBounds.Top + (e.CellBounds.Height - icon.Height) / 2);
            graphics.Restore(state);
            e.Handled = true;
        };
        foreach (var (name, label) in new[] { ("Modified", "修改日期"), ("Created", "创建日期") })
            Files.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = name, HeaderText = label,
                SortMode = DataGridViewColumnSortMode.Programmatic
            });
        Files.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Type", HeaderText = "类型", MinimumWidth = 100,
            Width = Math.Max(125, TextRenderer.MeasureText("XXXX XXX 文档", Font).Width + 20),
            SortMode = DataGridViewColumnSortMode.Programmatic
        });
        foreach (var name in new[] { "Modified", "Created", "Type" }) Files.Columns[name]!.DefaultCellStyle.ForeColor = Muted;
        Files.Columns["Modified"]!.Visible = Box.ShowModified;
        Files.Columns["Created"]!.Visible = Box.ShowCreated;
        Files.Columns["Type"]!.Visible = Box.ShowType;
        var type = Files.Columns["Type"]!;
        type.Width = SavedWidth(type, type.Width);
        // Record only a user edit to the header. Automatic date fitting and
        // the fill column must not overwrite a box's preferred widths.
        Dictionary<string, int>? beforeResize = null;
        grid.HeaderResizeStarted += () => beforeResize = Files.Columns.Cast<DataGridViewColumn>()
            .Where(c => c.Visible && c.Name != "Name").ToDictionary(c => c.Name, c => c.Width);
        grid.HeaderResizeFinished += () =>
        {
            if (beforeResize == null) return;
            var previous = beforeResize;
            beforeResize = null;
            bool changed = false;
            foreach (var (name, width) in previous)
            {
                var column = Files.Columns[name]!;
                if (column.Width == width) continue;
                Box.ColumnWidths[name] = column.Width;
                changed = true;
            }
            if (!changed) return;
            FitDateColumns();
            manager.Store.SaveEditedBox(Box);
        };
        Files.SizeChanged += (_, _) => FitDateColumns();
        DpiChanged += (_, _) => FitDateColumns();
        FitDateColumns();
        Files.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) { ShowFieldMenu(); return; }
            if (e.Button != MouseButtons.Left || e.ColumnIndex < 0) return;
            string name = Files.Columns[e.ColumnIndex].Name;
            Box.Descending = Box.Sort == name && !Box.Descending; Box.Sort = name;
            manager.Store.SaveEditedBox(Box); RefreshFiles(true);
        };
        grid.OpenRow += row => OpenFile((DesktopFile)Files.Rows[row].Tag!);
        grid.CanShowDragPreview = manager.CanPreviewDrop;
        Files.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) grid.OpenItem(e.RowIndex); };
        grid.DropFiles += point => manager.DropFiles(this, Selected().Select(file => file.Path).ToArray(), point);
        Files.CellMouseDown += (_, e) => { if (e.RowIndex >= 0 && e.Button == MouseButtons.Right && !Files.Rows[e.RowIndex].Selected) { Files.ClearSelection(); Files.Rows[e.RowIndex].Selected = true; } };
        Files.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { OpenSelected(); e.Handled = true; } };
        fileMenu.Items.Add("打开", null, (_, _) => OpenSelected());
        fileMenu.Items.Add("在资源管理器中定位", null, (_, _) => { if (Selected().FirstOrDefault() is DesktopFile f) Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + f.Path + "\"") { UseShellExecute = true }); });
        fileMenu.Items.Add("复制文件路径", null, (_, _) => { var paths = Selected().Select(f => f.Path).ToArray(); if (paths.Length > 0) Clipboard.SetText(string.Join(Environment.NewLine, paths)); });
        fileMenu.Items.Add(new ToolStripSeparator()); fileMenu.Items.Add("移出收纳", null, (_, _) => RemoveSelected());
        fileMenu.Items.Add(new ToolStripMenuItem("删除", null, (_, _) => DeleteSelected()) { ShortcutKeyDisplayString = "Delete" });
        fileMenu.Opening += (_, e) => { if (!Selected().Any()) e.Cancel = true; };
        Files.MouseDown += (_, _) => Native.SetFocus(Files.Handle);
    }

    private int SavedWidth(DataGridViewColumn column, int fallback) =>
        Math.Clamp(Box.ColumnWidths.GetValueOrDefault(column.Name, fallback), column.MinimumWidth, 65536);

    private void FitDateColumns()
    {
        var modified = Files.Columns["Modified"]!;
        var created = Files.Columns["Created"]!;
        var type = Files.Columns["Type"]!;
        if (!modified.Visible && !created.Visible) return;
        int available = Files.ClientSize.Width - Files.Columns["Name"]!.MinimumWidth -
            (type.Visible ? type.Width : 0) - SystemInformation.VerticalScrollBarWidth;
        int Measure(string text) => TextRenderer.MeasureText(text, Files.Font).Width +
            Files.DefaultCellStyle.Padding.Horizontal + 6;
        int compact = Math.Max(140, Measure("0000/00/00"));
        int full = Measure(new DateTime(2000, 12, 31, 23, 59, 59).ToString(TimestampFormat));
        int Required(DataGridViewColumn c) => c.Visible ? Math.Max(compact, SavedWidth(c, full)) : 0;
        int automatic = available >= Required(modified) + Required(created) ? full : compact;
        foreach (var column in new[] { modified, created })
        {
            column.MinimumWidth = compact;
            int width = SavedWidth(column, automatic);
            if (column.Width != width) column.Width = width;
        }
    }
    public void RefreshFiles(bool force = false)
    {
        var rows = new List<DesktopFile>();
        foreach (string path in Box.Paths)
        {
            if (manager.Store.ItemPath(Box, path) == null) continue;
            try { rows.Add(new DesktopFile(path, Box.ItemIdentities[path])); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (!force && rows.Count == displayed.Count && rows.Zip(displayed).All(pair =>
                pair.First.Path == pair.Second.Path && pair.First.Identity == pair.Second.Identity &&
                pair.First.Modified == pair.Second.Modified && pair.First.Created == pair.Second.Created))
            return;
        var current = rows;
        grid.CancelGesture();
        var selected = Selected().Select(f => (f.Path, f.Identity)).ToHashSet();
        Func<DesktopFile, object> sort = Box.Sort switch { "Modified" => f => f.Modified, "Created" => f => f.Created, "Type" => f => f.Type, _ => f => f.Name };
        var grouped = rows.OrderBy(file => !file.IsFolder);
        if (Box.GroupByType)
        {
            static string FileType(DesktopFile file) => file.IsFolder ? "" : file.Type;
            grouped = Box.Sort == "Type" && Box.Descending
                ? grouped.ThenByDescending(FileType, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(FileType, StringComparer.CurrentCultureIgnoreCase);
        }
        rows = (Box.Descending ? grouped.ThenByDescending(sort) : grouped.ThenBy(sort)).ToList();
        Files.SuspendLayout(); Files.Rows.Clear();
        foreach (var file in rows)
        {
            int index = Files.Rows.Add(file.Name, file.Modified.ToString(TimestampFormat), file.Created.ToString(TimestampFormat), file.Type);
            var row = Files.Rows[index];
            row.Tag = file; row.ContextMenuStrip = fileMenu; row.Cells[0].ToolTipText = file.Path;
        }
        Files.ClearSelection(); foreach (DataGridViewRow row in Files.Rows) row.Selected = row.Tag is DesktopFile f && selected.Contains((f.Path, f.Identity));
        foreach (DataGridViewColumn column in Files.Columns) column.HeaderCell.SortGlyphDirection = column.Name == Box.Sort ? Box.Descending ? SortOrder.Descending : SortOrder.Ascending : SortOrder.None;
        Files.ResumeLayout(); empty.Visible = rows.Count == 0; status.Text = rows.Count + " 个项目";
        displayed = current;
    }
    private IEnumerable<DesktopFile> Selected() => Files.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<DesktopFile>();
    private void Collect(IEnumerable<(string Path, string? Identity)> paths)
    {
        var errors = new List<string>();
        foreach (var (path, id) in paths) try { manager.Store.Add(Box, path, id); } catch (Exception ex) { errors.Add(Path.GetFileName(path) + "：" + ex.Message); }
        manager.RefreshAll(); if (errors.Count > 0) manager.Error(string.Join("\n", errors));
    }
    private void RemoveSelected() => RemoveFiles(Selected().Select(file => file.Path).ToArray());
    public void RemoveFiles(IEnumerable<string> paths)
    {
        var errors = new List<string>();
        foreach (string path in paths)
            try { manager.Store.Remove(Box, path); }
            catch (Exception ex) { errors.Add(Path.GetFileName(path) + "：" + ex.Message); }
        manager.RefreshAll();
        if (errors.Count > 0) manager.Error(string.Join("\n", errors));
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (Files.ContainsFocus && Native.GetForegroundWindow() == Handle)
        {
            if (keyData == Keys.Delete)
            {
                DeleteSelected();
                return true;
            }
            if (keyData == Keys.F2)
            {
                var files = Selected().ToArray();
                if (files.Length == 1) EditItemName("重命名", "确定", files[0].Name, files[0].IsFolder,
                    name => manager.Store.RenameItem(Box, files[0], name));
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void DeleteSelected()
    {
        var selected = Selected().ToArray();
        if (selected.Length == 0) return;
        string names = string.Join("\n", selected.Take(8).Select(file => file.Name));
        if (selected.Length > 8) names += $"\n… 共 {selected.Length} 个项目";
        if (MessageBox.Show(this, "将以下项目移入回收站？\n\n" + names, "删除文件",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        var errors = new List<string>();
        foreach (var file in selected)
        {
            try
            {
                manager.Store.RequireCurrent(Box, file);
                if (!RecycleBin.Send(file, Handle)) break;
                if (Native.Identity(file.Path) == file.Identity)
                    throw new IOException("Windows 未能移入回收站。");
                if (Box.ItemIdentities.GetValueOrDefault(file.Path) == file.Identity)
                    manager.Store.Remove(Box, file.Path);
            }
            catch (Exception ex) { errors.Add(file.Name + "：" + ex.Message); }
        }
        manager.RefreshAll();
        if (errors.Count > 0) manager.Error(string.Join("\n", errors));
    }

    private void OpenSelected()
    {
        if (Selected().FirstOrDefault() is DesktopFile file) OpenFile(file);
    }
    private void OpenFile(DesktopFile file)
    {
        try
        {
            manager.Store.RequireCurrent(Box, file);
            Process.Start(new ProcessStartInfo(file.Path) { UseShellExecute = true });
        }
        catch (Exception ex) { manager.Error(ex.Message); }
    }
    public void PickFiles()
    {
        using var picker = new DesktopPicker(manager.Store);
        if (picker.ShowDialog(this) == DialogResult.OK)
            Collect(picker.Chosen.Select(file => (file.Path, (string?)file.Identity)));
    }
    private readonly ContextMenuStrip newMenu = new();
    private void CreateItem(string name, bool directory = false) =>
        EditItemName("新建", "新建", name, directory, value => manager.Store.CreateItem(Box, value, directory));

    private void EditItemName(string caption, string action, string name, bool directory, Func<string, string> apply)
    {
        using var dialog = new NameDialog(caption, action, name, 255,
            directory ? name.Length : Path.GetFileNameWithoutExtension(name).Length);
        while (dialog.ShowDialog(this) == DialogResult.OK)
        {
            try
            {
                string path = apply(dialog.InputName);
                manager.RefreshAll();
                Files.ClearSelection();
                foreach (DataGridViewRow row in Files.Rows)
                    if (row.Tag is DesktopFile file && file.Path == path)
                    {
                        Files.CurrentCell = row.Cells[0];
                        row.Selected = true;
                        break;
                    }
                return;
            }
            catch (Exception ex) { manager.Error(ex.Message); }
        }
    }
    private void Rename()
    {
        if (IsDisposed || editingTitle) return;
        FinishPointer(false);
        editingTitle = true;
        titleInput.Text = Box.Name;
        title.Visible = false;
        titleInput.Visible = true;
        titleInput.BringToFront();
        Native.SetForegroundWindow(Handle);
        titleInput.Focus();
        titleInput.SelectAll();
    }
    private void FinishRename(bool commit)
    {
        if (!editingTitle) return;
        editingTitle = false;
        string name = titleInput.Text.Trim();
        titleInput.Visible = false;
        title.Visible = true;
        if (!commit || name.Length == 0 || name == Box.Name) return;
        string previous = Box.Name;
        Box.Name = name;
        try { manager.Store.SaveEditedBox(Box); }
        catch (Exception ex) { Box.Name = previous; manager.Error(ex.Message); return; }
        title.Text = name;
        Text = Program.Product + " · " + name;
    }
    private void OpenMenu()
    {
        MenuCount++;
        PrepareMenu();
        boxMenu?.Dispose();
        var menu = boxMenu = new ContextMenuStrip();
        menu.Items.Add("收纳文件", null, (_, _) => PickFiles());
        menu.Items.Add("移出所选文件", null, (_, _) => RemoveSelected()).Enabled = Selected().Any();
        menu.Items.Add("重命名", null, (_, _) => BeginInvoke(Rename));
        var columns = new ToolStripMenuItem("显示列");
        AddFieldChoices(columns.DropDown);
        menu.Items.Add(columns);
        var groupByType = new ToolStripMenuItem("优先按类型排序") { Checked = Box.GroupByType, CheckOnClick = true };
        groupByType.CheckedChanged += (_, _) =>
        {
            Box.GroupByType = groupByType.Checked;
            manager.Store.SaveEditedBox(Box);
            RefreshFiles(true);
        };
        menu.Items.Add(groupByType);
        menu.Items.Add("新建收纳盒", null, (_, _) => manager.NewBox());
        menu.Items.Add("刷新", null, (_, _) => RefreshFiles(true));
        if (manager.Verification) menu.Items.Add("检查桌面模式", null, (_, _) => manager.EnterDesktopVerification(this));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("解散收纳盒", null, (_, _) => manager.Dissolve(this));
        menu.Show(menuButton, new Point(0, menuButton.Height));
    }
    public void SetDesktopVisibility(bool visible)
    {
        if (!visible && Native.IsWindowVisible(Handle))
        {
            FinishRename(true);
            FinishPointer(commit: false);
            grid.CancelGesture();
            boxMenu?.Close();
            fieldMenu?.Close();
            fileMenu.Close();
            newMenu.Close();
        }
        Native.SetDesktopBoxVisible(Handle, visible);
    }
    private void PrepareMenu()
    {
        FinishPointer(false);
        FinishRename(true);
        grid.CancelGesture();
        Native.SetForegroundWindow(Handle);
    }

    private void ShowFieldMenu()
    {
        PrepareMenu();
        fieldMenu?.Dispose();
        fieldMenu = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = false };
        AddFieldChoices(fieldMenu);
        fieldMenu.Show(MousePosition);
    }

    private void AddFieldChoices(ToolStripDropDown menu)
    {
        menu.Closing += (_, e) =>
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true;
        };
        foreach (string name in new[] { "Type", "Created", "Modified" })
        {
            var column = Files.Columns[name]!;
            var item = new ToolStripMenuItem(column.HeaderText) { Checked = column.Visible, CheckOnClick = true };
            item.CheckedChanged += (_, _) => SetColumnVisibility(name, item.Checked);
            menu.Items.Add(item);
        }
    }
    private void SetColumnVisibility(string name, bool visible)
    {
        var column = Files.Columns[name]!;
        if (!visible && Files.CurrentCell?.OwningColumn == column) Files.CurrentCell = null;
        column.Visible = visible;
        switch (name)
        {
            case "Modified": Box.ShowModified = visible; break;
            case "Created": Box.ShowCreated = visible; break;
            case "Type": Box.ShowType = visible; break;
        }
        bool sortChanged = !visible && Box.Sort == name;
        if (sortChanged) { Box.Sort = "Name"; Box.Descending = false; }
        manager.Store.SaveEditedBox(Box);
        FitDateColumns();
        if (sortChanged) RefreshFiles(true);
        else Files.Invalidate(true);
    }
    private BoxEdge ResizeEdge(Point p)
    {
        bool onX = p.X < ResizeBorder || p.X >= ClientSize.Width - ResizeBorder;
        bool onY = p.Y < ResizeBorder || p.Y >= ClientSize.Height - ResizeBorder;
        BoxEdge result = BoxEdge.None;
        if (onX || onY && (p.X < CornerSpan || p.X >= ClientSize.Width - CornerSpan))
            result |= p.X < ClientSize.Width / 2 ? BoxEdge.Left : BoxEdge.Right;
        if (onY || onX && (p.Y < CornerSpan || p.Y >= ClientSize.Height - CornerSpan))
            result |= p.Y < ClientSize.Height / 2 ? BoxEdge.Top : BoxEdge.Bottom;
        return result;
    }
    private void StartMove(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (e.Clicks == 2) Rename();
        else BeginPointer((Control)sender!, BoxEdge.None);
    }
    private void BeginPointer(Control control, BoxEdge edge)
    {
        FinishPointer(false);
        FinishRename(true);
        grid.CancelGesture();
        Native.SetForegroundWindow(Handle);
        if (!Native.GetCursorPos(out down) || !Native.GetWindowRect(Handle, out original)) return;
        pointerOwner = control;
        resizing = edge;
        resizeBounds = original.Bounds;
        control.Capture = true;
        pointerTimer.Start();
    }
    private void MovePointer(object? sender, MouseEventArgs e)
    {
        if (pointerOwner == sender && (e.Button & MouseButtons.Left) != 0) UpdatePointer();
    }
    private void UpdatePointer()
    {
        if (pointerOwner == null || !Native.GetCursorPos(out var point)) return;
        TrackPointer(point);
    }
    private void TrackPointer(Native.Point point)
    {
        int dx = point.X - down.X, dy = point.Y - down.Y;
        if (resizing == BoxEdge.None)
        {
            var proposed = new Point(original.Left + dx, original.Top + dy);
            if (proposed != Location) manager.MoveBox(this, proposed);
            return;
        }
        int left = original.Left, right = original.Right, top = original.Top, bottom = original.Bottom;
        if ((resizing & BoxEdge.Left) != 0) left = Math.Min(left + dx, right - MinimumSize.Width);
        if ((resizing & BoxEdge.Right) != 0) right = Math.Max(right + dx, left + MinimumSize.Width);
        if ((resizing & BoxEdge.Top) != 0) top = Math.Min(top + dy, bottom - MinimumSize.Height);
        if ((resizing & BoxEdge.Bottom) != 0) bottom = Math.Max(bottom + dy, top + MinimumSize.Height);
        var bounds = manager.SnapBox(this, Rectangle.FromLTRB(left, top, right, bottom), resizing);
        if (bounds == resizeBounds) return;
        resizeBounds = bounds;
        resizeOutline ??= new ResizeOutline();
        resizeOutline.Bounds = bounds;
        if (!resizeOutline.Visible) resizeOutline.Show(this);
    }
    private void FinishPointer(bool commit)
    {
        if (pointerOwner is not Control owner) return;
        pointerOwner = null;
        bool moved = resizing == BoxEdge.None;
        resizing = BoxEdge.None;
        pointerTimer.Stop();
        if (owner.Capture) owner.Capture = false;
        resizeOutline?.Hide();
        var bounds = !commit ? original.Bounds : moved ? Bounds : resizeBounds;
        if (bounds != Bounds)
        {
            // A top/left resize moves the origin. Reusing the layered window's
            // old pixels can leave a second copy of the title and grid below it.
            const uint noCopyBits = 0x100;
            Native.PositionDesktopBox(Handle, bounds.X, bounds.Y, bounds.Width, bounds.Height, noCopyBits);
            PerformLayout();
            Native.RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x1 | 0x4 | 0x80 | 0x100 | 0x400);
        }
        if (!commit || bounds == original.Bounds) return;
        if (moved) MoveCount++;
        SaveBounds();
    }
    private void StopPointer(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || sender != pointerOwner) return;
        UpdatePointer();
        FinishPointer(true);
    }
    public void ApplyOpacity()
    {
        if (manager.Verification) Opacity = BoxOpacity / 100.0;
        else if (Attached) Native.SetBoxOpacity(Handle, BoxOpacity);
    }
    internal void SaveBounds()
    {
        if (!IsHandleCreated || !Native.GetWindowRect(Handle, out var rect) ||
            rect.Bounds.Width <= 0 || rect.Bounds.Height <= 0 || Native.IsIconic(Handle))
            throw new IOException("无法读取收纳盒位置，已保留原布局。");
        var previous = (Box.X, Box.Y, Box.Width, Box.Height);
        Box.X = rect.Left; Box.Y = rect.Top; Box.Width = rect.Bounds.Width; Box.Height = rect.Bounds.Height;
        try { manager.Store.SaveEditedBox(Box); }
        catch { (Box.X, Box.Y, Box.Width, Box.Height) = previous; throw; }
    }
    public void AttachToDesktop() { Native.GetWindowRect(Handle, out var rect); Native.Attach(this, rect.Left, rect.Top); }
    public void CaptureNativeWindow(string path)
    {
        using var bitmap = new Bitmap(Width, Height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var dc = graphics.GetHdc();
            try { if (!Native.PrintWindow(Handle, dc, 0)) throw new InvalidOperationException("原生窗口截图失败。"); }
            finally { graphics.ReleaseHdc(dc); }
        }
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
    public object Diagnostics()
    {
        Native.GetWindowRect(Handle, out var rect);
        return new { Box.Id, Box.Name, Hwnd = Handle.ToInt64(), Owner = Native.GetWindow(Handle, 4).ToInt64(), DesktopHost = Native.DesktopHost().ToInt64(), Attached, ShowInTaskbar = (Native.GetWindowLong(Handle, -20) & Native.WS_EX_TOOLWINDOW) == 0 && Native.GetWindow(Handle, 4) == IntPtr.Zero, IsChild = (Native.GetWindowLong(Handle, -16) & Native.WS_CHILD) != 0, Style = Native.GetWindowLong(Handle, -16), ExStyle = Native.GetWindowLong(Handle, -20), Bounds = new { rect.Left, rect.Top, Width = rect.Right - rect.Left, Height = rect.Bottom - rect.Top }, MoveCount, MenuCount, Files = Files.Rows.Count };
    }
    private static Point ClampLocation(int x, int y, int width, int height)
    {
        Rectangle area = Screen.FromPoint(new Point(x, y)).WorkingArea;
        return new Point(Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - width)), Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - height)));
    }
    private void UpdateRegion()
    {
        if (IsHandleCreated && Width >= 20 && Height >= 20) Native.RoundWindow(Handle, Width, Height);
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateRegion();
    }
    protected override void OnPaint(PaintEventArgs e) { base.OnPaint(e); using var pen = new Pen(Color.FromArgb(83, 83, 83)); e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1); }
    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x46 && message.LParam != IntPtr.Zero && Attached && manager?.Verification != true)
        {
            var position = Marshal.PtrToStructure<Native.WindowPosition>(message.LParam);
            if ((position.Flags & 0x40u) != 0 && manager!.BoxesHidden)
                position.Flags = (position.Flags & ~0x40u) | 0x80u;
            var after = Native.DesktopInsertAfter(Handle);
            if (after == Handle) position.Flags |= 0x4u;
            else { position.InsertAfter = after; position.Flags &= ~0x4u; }
            position.Flags |= 0x10u | 0x200u;
            Marshal.StructureToPtr(position, message.LParam, false);
        }
        if (message.Msg == 0x1F) FinishPointer(false); // WM_CANCELMODE
        if (message.Msg == 0x21 && Attached && !editingTitle) { message.Result = new IntPtr(3); return; }
        base.WndProc(ref message);
    }
}

internal enum Glyph { Add, Gear, Close }
internal sealed class GlyphButton : Control
{
    private readonly Glyph glyph;
    private bool hover;
    public GlyphButton(Glyph glyph)
    {
        this.glyph = glyph; Cursor = Cursors.Hand; TabStop = true; AccessibleRole = AccessibleRole.PushButton;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
        MouseEnter += (_, _) => { hover = true; Invalidate(); }; MouseLeave += (_, _) => { hover = false; Invalidate(); };
        KeyDown += (_, e) => { if (e.KeyCode is Keys.Enter or Keys.Space) OnClick(EventArgs.Empty); };
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e); var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        if (hover) { using var b = new SolidBrush(Color.FromArgb(53, 53, 53)); g.FillEllipse(b, 2, 2, Width - 4, Height - 4); }
        using var pen = new Pen(Color.Gainsboro, 1.5f); int x = Width / 2, y = Height / 2;
        if (glyph == Glyph.Add) { g.DrawLine(pen, x - 5, y, x + 5, y); g.DrawLine(pen, x, y - 5, x, y + 5); }
        else if (glyph == Glyph.Gear)
        {
            g.TranslateTransform(x, y);
            pen.LineJoin = LineJoin.Round;
            var teeth = new PointF[32];
            for (int i = 0; i < teeth.Length; i++)
            {
                double angle = (i - 0.5) * Math.PI / 16;
                float radius = i % 4 < 2 ? 7.5f : 5.6f;
                teeth[i] = new PointF(radius * (float)Math.Cos(angle), radius * (float)Math.Sin(angle));
            }
            g.DrawPolygon(pen, teeth);
            g.DrawEllipse(pen, -2.5f, -2.5f, 5, 5);
        }
        else if (glyph == Glyph.Close) { g.DrawLine(pen, x - 4, y - 4, x + 4, y + 4); g.DrawLine(pen, x + 4, y - 4, x - 4, y + 4); }
    }
}
