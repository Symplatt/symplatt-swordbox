using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SwordBox;

public sealed class DesktopManager : ApplicationContext
{
    public Storage Store { get; }
    public bool Stopping { get; private set; }
    public bool Verification { get; private set; }
    private readonly EventWaitHandle stop, show, create;
    private readonly EventWaitHandle settings;
    private readonly bool createInitially;
    private readonly bool allowStartupChanges;
    private readonly string? diagnostic;
    private readonly List<DesktopBox> boxes = new();
    private readonly List<FileSystemWatcher> watchers = new();
    private readonly DesktopIcons? desktopIcons;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer desktopTransition = new() { Interval = 10 };
    private readonly Control dispatch = new();
    private NotifyIcon? tray;
    private ContextMenuStrip? trayMenu;
    private ToolStripMenuItem? closedMenu;
    private Icon? trayIcon;
    private SettingsForm? settingsForm;
    private int? previewOpacity;
    internal int CurrentOpacity => previewOpacity ?? Store.Config.BoxOpacity;
    private readonly Native.WinEventProc foregroundChanged;
    private IntPtr foregroundHook;
    private long desktopTransitionEnd;
    public bool BoxesHidden => Store.Config.BoxesHidden;
    private int ticks;
    public DesktopManager(Storage store, EventWaitHandle stop, EventWaitHandle show, EventWaitHandle create, EventWaitHandle settings, bool createInitially, string? diagnostic, bool verification, bool allowStartupChanges)
    {
        Store = store;
        this.stop = stop;
        this.show = show;
        this.create = create;
        this.settings = settings;
        this.createInitially = createInitially;
        this.diagnostic = diagnostic;
        this.allowStartupChanges = allowStartupChanges;
        if (allowStartupChanges) desktopIcons = new DesktopIcons(dispatch);
        Verification = verification;
        foregroundChanged = async (_, _, window, _, _, _, _) =>
        {
            if (Verification || Stopping || BoxesHidden) return;
            if (Native.IsDesktopDropTarget(window))
            {
                // Explorer can raise the desktop a few frames after the foreground event.
                desktopTransitionEnd = Environment.TickCount64 + 250;
                desktopTransition.Start();
            }
            else desktopTransition.Stop();
            UpdateDesktopVisibility();
            if (!desktopTransition.Enabled) return;
            var handles = boxes.Where(box => !box.IsDisposed && box.IsHandleCreated).Select(box => box.Handle).ToHashSet();
            long deadline = desktopTransitionEnd;
            if (handles.Count > 0 && await Task.Run(() => Native.WaitForDesktopRaise(window, handles, deadline)) &&
                desktopTransition.Enabled && desktopTransitionEnd == deadline && Native.GetForegroundWindow() == window)
                UpdateDesktopVisibility();
        };
        desktopTransition.Tick += (_, _) =>
        {
            if (Stopping || BoxesHidden || Environment.TickCount64 >= desktopTransitionEnd)
            {
                desktopTransition.Stop();
                return;
            }
            foreach (var box in boxes)
                if (!box.IsDisposed && box.IsHandleCreated)
                    Native.KeepAboveDesktop(box.Handle);
        };
    }
    public void Start()
    {
        _ = dispatch.Handle;
        foregroundHook = Native.WatchForeground(foregroundChanged);
        foreach (var box in Store.Config.Boxes.ToArray()) ShowBox(box);
        if (createInitially) NewBox();
        trayIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("新建收纳盒", null, (_, _) => NewBox());
        closedMenu = new ToolStripMenuItem("恢复已关闭的收纳盒");
        trayMenu.Items.Add(closedMenu);
        trayMenu.Opening += (_, _) => RefreshClosedMenu();
        trayMenu.Items.Add("刷新收纳盒", null, (_, _) => RefreshDesktopBoxes(force: true));
        string VisibilityText() => BoxesHidden ? "显示收纳盒" : "隐藏收纳盒";
        var visibility = new ToolStripMenuItem(VisibilityText());
        visibility.Click += (_, _) =>
        {
            Store.Config.BoxesHidden = !BoxesHidden;
            try { Store.Save(); }
            catch (Exception ex) { Store.Config.BoxesHidden = !BoxesHidden; Error(ex.Message); return; }
            visibility.Text = VisibilityText();
            UpdateDesktopVisibility();
        };
        trayMenu.Items.Add(visibility);
        trayMenu.Items.Add("设置", null, (_, _) => OpenSettings());
        trayMenu.Items.Add("软件信息", null, (_, _) =>
            MessageBox.Show(Program.Product + "\n版本 " + Program.Version + "\n版权所有 © 2026 Symplatt\nWindows 11 x64",
                "软件信息", MessageBoxButtons.OK, MessageBoxIcon.Information));
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出并恢复桌面图标", null, (_, _) => Stop());
        tray = new NotifyIcon
        {
            Text = Program.Product,
            Icon = trayIcon ?? SystemIcons.Application,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        tray.DoubleClick += (_, _) => NewBox();
        foreach (var desktop in Store.Desktops.Where(Directory.Exists))
        {
            var watcher = new FileSystemWatcher(desktop)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                SynchronizingObject = dispatch
            };
            watcher.Created += (_, e) => desktopIcons?.InvalidateLayout(e.FullPath);
            watcher.Deleted += (_, e) => desktopIcons?.InvalidateLayout(e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                if (Stopping) return;
                desktopIcons?.InvalidateLayout(e.OldFullPath);
                if (Store.Tracks(e.OldFullPath))
                {
                    Store.TrackRename(e.OldFullPath, e.FullPath);
                    RefreshAll();
                }
            };
            watcher.Error += (_, _) => desktopIcons?.InvalidateLayout();
            watcher.EnableRaisingEvents = true; watchers.Add(watcher);
        }
        SyncDesktopIcons();
        timer.Tick += (_, _) => Tick(); timer.Start();
    }
    private void ShowBox(Box box, bool created = false)
    {
        var form = new DesktopBox(this, box);
        try
        {
            _ = form.Handle;
            if (!Verification) Native.Attach(form, form.Left, form.Top);
            form.Show();
            // Existing windows may be temporarily clamped by a different monitor.
            // Only an actual edit or creation should change the saved rectangle.
            if (created) form.SaveBounds();
            boxes.Add(form);
            UpdateDesktopVisibility();
        }
        catch { form.Dispose(); throw; }
    }
    private void Tick()
    {
        if (Stopping) return;
        if (stop.WaitOne(0)) { Stop(); return; }
        if (create.WaitOne(0)) NewBox();
        if (settings.WaitOne(0)) OpenSettings();
        if (show.WaitOne(0)) { if (boxes.Count == 0) NewBox(); else foreach (var box in boxes) box.Invalidate(true); }
        UpdateDesktopVisibility();
        if (++ticks % 4 != 0) return;
        RefreshDesktopBoxes(force: false);
        if (diagnostic != null) WriteDiagnostic(diagnostic);
    }

    private void RefreshDesktopBoxes(bool force)
    {
        if (Native.DesktopHost() == IntPtr.Zero) return;
        foreach (var box in boxes.ToArray())
        {
            if (box.IsDisposed || !box.IsHandleCreated || !Native.IsWindow(box.Handle))
            {
                // Add the replacement before dropping the record, so a failed creation can retry.
                ShowBox(box.Box);
                boxes.Remove(box);
                box.Dispose();
                continue;
            }
            if (!Verification && (!box.Attached || force))
                box.AttachToDesktop();
            box.RefreshFiles(force);
            if (force && Native.IsWindowVisible(box.Handle))
                Native.RedrawWindow(box.Handle, IntPtr.Zero, IntPtr.Zero, 0x1 | 0x100 | 0x80 | 0x400);
        }
        SyncDesktopIcons(force);
        if (force) UpdateDesktopVisibility();
    }
    public void NewBox()
    {
        Native.GetCursorPos(out var point);
        var box = Store.CreateBox();
        box.Name = "收纳盒 " + (Store.Config.Boxes.Count + 1);
        box.X = point.X - 20;
        box.Y = point.Y - 20;
        Store.Config.Boxes.Add(box);
        try { ShowBox(box, created: true); }
        catch { Store.Config.Boxes.Remove(box); throw; }
    }
    public void Dissolve(DesktopBox box)
    {
        int index = Store.Config.Boxes.IndexOf(box.Box);
        if (index < 0) return;
        Store.Config.Boxes.RemoveAt(index);
        try { Store.Save(); }
        catch (Exception ex) { Store.Config.Boxes.Insert(index, box.Box); Error(ex.Message); return; }
        boxes.Remove(box); box.Dispose();
        SyncDesktopIcons();
    }
    public void CloseBox(DesktopBox box)
    {
        try
        {
            Store.CloseBox(box.Box);
            boxes.Remove(box);
            box.Dispose();
            SyncDesktopIcons();
        }
        catch (Exception ex) { Error(ex.Message); }
    }

    private void RefreshClosedMenu()
    {
        var menu = closedMenu!;
        foreach (var item in menu.DropDownItems.Cast<ToolStripItem>().ToArray()) item.Dispose();
        foreach (var box in Store.Config.ClosedBoxes.AsEnumerable().Reverse())
            menu.DropDownItems.Add(box.Name, null, (_, _) =>
            {
                try
                {
                    Store.ReopenBox(box);
                    try { ShowBox(box); SyncDesktopIcons(); }
                    catch { Store.CloseBox(box); throw; }
                }
                catch (Exception ex) { Error(ex.Message); }
            });
        menu.Enabled = menu.DropDownItems.Count != 0;
    }
    public void RefreshAll()
    {
        foreach (var box in boxes) box.RefreshFiles(true);
        SyncDesktopIcons();
    }

    private void SyncDesktopIcons(bool force = true)
    {
        if (desktopIcons == null) return;
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Only suppress icons for rows that the user can actually open in a box.
        foreach (var box in boxes)
            foreach (var file in box.DisplayedFiles) paths[file.Path] = file.Identity;
        desktopIcons.Sync(paths, force);
    }
    public void MoveBox(DesktopBox box, Point location)
    {
        var snapped = SnapBox(box, new Rectangle(location, box.Size));
        Native.PositionDesktopBox(box.Handle, snapped.X, snapped.Y, snapped.Width, snapped.Height);
    }

    internal Rectangle SnapBox(DesktopBox box, Rectangle proposed, BoxEdge resizing = BoxEdge.None)
    {
        var neighbors = new List<Rectangle>();
        foreach (var other in boxes)
            if (other != box && other.IsHandleCreated && Native.IsWindowVisible(other.Handle) &&
                Native.GetWindowRect(other.Handle, out var bounds))
                neighbors.Add(bounds.Bounds);
        return BoxSnap.Bounds(proposed, Screen.FromRectangle(proposed).WorkingArea, neighbors,
            box.DeviceDpi, resizing, box.MinimumSize);
    }
    private void UpdateDesktopVisibility()
    {
        if (Verification || Stopping) return;
        foreach (var box in boxes)
            if (!box.IsDisposed && box.IsHandleCreated) box.SetDesktopVisibility(!BoxesHidden);
    }
    public bool CanPreviewDrop(Point point)
    {
        IntPtr window = Native.WindowAt(point);
        return Native.IsDesktopDropTarget(window) ||
            boxes.Any(box => box.IsHandleCreated && box.Handle == window);
    }
    public void DropFiles(DesktopBox source, string[] paths, Point point)
    {
        if (paths.Length == 0 || Stopping) return;
        var window = Native.WindowAt(point);
        var target = boxes.FirstOrDefault(box => box.IsHandleCreated && box.Handle == window);
        if (target == source) return;
        if (target != null)
        {
            try { Store.Transfer(source.Box, target.Box, paths); RefreshAll(); }
            catch (Exception ex) { Error(ex.Message); }
        }
        else if (Native.IsDesktopDropTarget(window))
            source.RemoveFiles(paths);
    }
    private void PreviewOpacity(int? opacity)
    {
        previewOpacity = opacity;
        foreach (var box in boxes) box.ApplyOpacity();
    }

    public void OpenSettings()
    {
        if (settingsForm == null || settingsForm.IsDisposed)
        {
            settingsForm = new SettingsForm(allowStartupChanges, trayIcon, Store.Config.BoxOpacity, opacity =>
            {
                int previous = Store.Config.BoxOpacity;
                Store.Config.BoxOpacity = opacity;
                try { Store.Save(); }
                catch { Store.Config.BoxOpacity = previous; throw; }
            }, opacity => PreviewOpacity(opacity));
            settingsForm.FormClosed += (_, _) => PreviewOpacity(null);
            settingsForm.Show();
        }
        if (settingsForm.WindowState == FormWindowState.Minimized)
            settingsForm.WindowState = FormWindowState.Normal;
        if (!Native.IsWindowVisible(settingsForm.Handle))
            Native.ShowWindow(settingsForm.Handle, 5); // SW_SHOW after a hidden launch.
        settingsForm.Activate();
    }
    public void EnterDesktopVerification(DesktopBox box)
    {
        // This diagnostic transition preserves the HWND so a UI test can keep
        // observing the exact same surface after it becomes a desktop tool window.
        Verification = false;
        box.AttachToDesktop();
        UpdateDesktopVisibility();
        object? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type != null) { shell = Activator.CreateInstance(type); type.InvokeMember("ToggleDesktop", System.Reflection.BindingFlags.InvokeMethod, null, shell, null); }
        }
        finally { if (shell != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }
    public void Error(string message) => MessageBox.Show(message, Program.Product, MessageBoxButtons.OK, MessageBoxIcon.Information);
    public void Stop()
    {
        if (Stopping) return; Stopping = true; timer.Stop();
        desktopIcons?.Sync(new(StringComparer.OrdinalIgnoreCase), force: true);
        foreach (var box in boxes) box.Dispose(); boxes.Clear(); tray?.Dispose(); ExitThread();
    }
    private void WriteDiagnostic(string path)
    {
        var topLevel = new List<long>();
        Native.EnumWindows((hwnd, _) => { Native.GetWindowThreadProcessId(hwnd, out var pid); if (pid == Environment.ProcessId && Native.IsWindowVisible(hwnd)) topLevel.Add(hwnd.ToInt64()); return true; }, IntPtr.Zero);
        var taskbarEligible = topLevel.Where(h => (Native.GetWindowLong(new IntPtr(h), -20) & Native.WS_EX_TOOLWINDOW) == 0 && Native.GetWindow(new IntPtr(h), 4) == IntPtr.Zero).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(new { Version = Program.Version, Pid = Environment.ProcessId, DesktopHost = Native.DesktopHost().ToInt64(), DesktopIcons = desktopIcons?.Status, VisibleTopLevelWindows = topLevel, TaskbarEligibleWindows = taskbarEligible, Boxes = boxes.Select(b => b.Diagnostics()).ToArray() }, new JsonSerializerOptions { WriteIndented = true }));
        var preview = boxes.FirstOrDefault(box => box.IsHandleCreated && Native.IsWindowVisible(box.Handle));
        if (preview != null && !File.Exists(Path.ChangeExtension(path, ".png"))) preview.CaptureNativeWindow(Path.ChangeExtension(path, ".png"));
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            desktopIcons?.Dispose();
            desktopTransition.Dispose();
            if (foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(foregroundHook);
            tray?.Dispose();
            trayMenu?.Dispose();
            settingsForm?.Dispose();
            trayIcon?.Dispose();
            foreach (var watcher in watchers) watcher.Dispose();
            dispatch.Dispose();
            foreach (var box in boxes) box.Dispose();
        }
        base.Dispose(disposing);
    }
}
