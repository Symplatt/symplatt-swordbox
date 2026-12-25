using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CSharp.RuntimeBinder;

namespace SwordBox;

internal sealed class DesktopIcons : IDisposable
{
    private const string RegionOwner = "Symplatt.SwordBox.DesktopIconRegion";
    private readonly Native.WinEventProc layoutChanged;
    private readonly System.Windows.Forms.Control dispatch;
    private readonly StringBuilder pathBuffer = new(32768);
    private Dictionary<string, string> collected = new(StringComparer.OrdinalIgnoreCase);
    private IntPtr layoutHook;
    private IntPtr observedList;
    private IntPtr expectedRegion;
    private long nextCheck;
    private int revision;
    private bool syncing;
    private bool queued;
    private bool refreshAgain;
    private bool disposed;
    internal string Status { get; private set; } = "";

    public DesktopIcons(System.Windows.Forms.Control dispatch)
    {
        this.dispatch = dispatch;
        // WinEvents are delivered on our UI thread. Do not re-enter Explorer from
        // the callback. Coalesce the notifications from one drag or selection.
        layoutChanged = (_, eventId, window, objectId, childId, _, _) =>
        {
            if (disposed || window != observedList || objectId != -4) return; // OBJID_CLIENT
            if (eventId is 0x8000 or 0x8001 or 0x8004 or 0x800C || eventId == 0x800B && childId > 0)
            {
                // Explorer expands icon labels during drag-over. Do not remove
                // and recreate the desktop's hit region under a live drop.
                if (eventId == 0x800B && IsDragging())
                {
                    nextCheck = 0;
                    return;
                }
                if (childId > 0 && eventId == 0x8001) Restore();
                InvalidateLayout();
            }
            else if (eventId is 0x8006 or 0x8007 or 0x8009) // selection, add, within
                QueueRefresh();
        };
    }

    private static bool IsDragging() => Native.IsKeyHeld(1) || Native.IsKeyHeld(2);

    public void InvalidateLayout(string? changedPath = null)
    {
        if (disposed || collected.Count == 0) return;
        // Explorer broadcasts destroy/create for the entire list on ShellNew.
        // Do not expose every icon for each broadcast. Drop a stale region at
        // once when the underlying file disappears or gets replaced.
        if (changedPath != null && collected.TryGetValue(changedPath, out string? id) &&
            Native.Identity(changedPath) != id) Restore();
        revision++;
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (syncing) { refreshAgain = true; return; }
        if (queued || disposed) return;
        queued = true;
        dispatch.BeginInvoke(() =>
        {
            queued = false;
            if (collected.Count > 0) Refresh();
        });
    }

    public void Sync(Dictionary<string, string> paths, bool force)
    {
        if (disposed) return;
        bool changed = paths.Count != collected.Count ||
            paths.Any(pair => collected.GetValueOrDefault(pair.Key) != pair.Value);
        if (!changed && !force && (paths.Count == 0 || IsDragging() ||
            Environment.TickCount64 < nextCheck && RegionMatches())) return;
        collected = paths;
        if (changed) revision++;
        Refresh();
    }

    private void Refresh()
    {
        if (disposed) return;
        if (syncing) { refreshAgain = true; return; }
        if (collected.Count == 0)
        {
            StopWatching();
            Status = "No collected icons";
            return;
        }
        syncing = true;
        try
        {
            bool valid = false;
            int snapshot = revision;
            Status = $"Desktop view unavailable ({collected.Count} collected)";
            WithView((view, list) =>
            {
                if (!Watch(list) || view is not IFolderView items ||
                    items.ItemCount(2, out int count) != 0 || !Native.GetWindowRect(list, out var window)) return;

                var iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
                if (AccessibleObjectFromWindow(list, 0xFFFFFFFC, iid, out object accessible) != 0) return;
                try
                {
                    var bounds = window.Bounds;
                    var holes = new List<Rectangle>();
                    var visible = new List<Rectangle>();
                    dynamic children = accessible;
                    int accessibleCount = children.accChildCount;
                    if (accessibleCount < count) return;
                    bool editing = Native.FindWindowEx(list, IntPtr.Zero, "Edit", null) != IntPtr.Zero;
                    for (int index = 0; index < count; index++)
                    {
                        int child = index + 1;
                        children.accLocation(out int x, out int y, out int width, out int height, child);
                        if (width <= 0 || height <= 0) return;
                        var area = Rectangle.Intersect(bounds, new Rectangle(x, y, width, height));
                        if (area.Width <= 0 || area.Height <= 0) continue;
                        area.Offset(-bounds.X, -bounds.Y);
                        if (Match(view, items, accessible, index, area, editing)) holes.Add(area);
                        else visible.Add(area);
                    }
                    if (items.ItemCount(2, out int latest) != 0 || latest != count ||
                        (int)children.accChildCount != accessibleCount || snapshot != revision || disposed ||
                        !Native.GetWindowRect(list, out var current) || current.Bounds != bounds) return;

                    holes.RemoveAll(area => visible.Any(area.IntersectsWith));
                    valid = ApplyRegion(list, bounds, holes);
                    Status = $"Matched {holes.Count} of {collected.Count}, verified {(valid ? holes.Count : 0)}";
                    nextCheck = valid && holes.Count == collected.Count ? Environment.TickCount64 + 5000 : 0;
                }
                catch (ArgumentException) { } // ShellNew can replace a child during enumeration.
                finally { Marshal.ReleaseComObject(accessible); }
            });
            if (!valid || snapshot != revision) Restore();
        }
        finally
        {
            syncing = false;
            if (refreshAgain) { refreshAgain = false; QueueRefresh(); }
        }
    }

    private bool Match(IShellView view, IFolderView items, object accessible, int index, Rectangle area, bool editing)
    {
        if (items.Item(index, out var id) != 0 || id == IntPtr.Zero) return false;
        try
        {
            pathBuffer.Clear();
            if (!SHGetPathFromIDListEx(id, pathBuffer, (uint)pathBuffer.Capacity, 0)) return false;
            string path = pathBuffer.ToString();
            if (!collected.TryGetValue(path, out var identity) || Native.Identity(path) != identity) return false;

            // MSAA indices are transient and labels can be identical. Cross-check
            // the actual icon position by PIDL before touching its selection or area.
            if (items.GetItemPosition(id, out var pos) != 0 ||
                pos.X < area.Left || pos.X >= area.Right || Math.Abs(pos.Y - area.Top) > area.Height / 4)
                return false;

            dynamic children = accessible;
            const int selected = 2;
            if (((int)children.accState[index + 1] & selected) == 0) return true;
            // A clipped icon is still a shell selection (including after Ctrl+A).
            // Deselect only this exact PIDL. Never change focus or select by index.
            const uint deselectWithoutFocus = 0x40000000;
            return !editing && view.SelectItem(id, deselectWithoutFocus) == 0 &&
                ((int)children.accState[index + 1] & selected) == 0;
        }
        finally { Marshal.FreeCoTaskMem(id); }
    }

    private bool Watch(IntPtr list)
    {
        if (observedList == list && layoutHook != IntPtr.Zero) return true;
        StopWatching();
        uint thread = Native.GetWindowThreadProcessId(list, out uint process);
        if (process == 0 || thread == 0) return false;
        layoutHook = SetWinEventHook(0x8000, 0x800C, IntPtr.Zero, layoutChanged, process, thread, 0);
        if (layoutHook == IntPtr.Zero) return false;
        observedList = list;
        return true;
    }

    private void StopWatching()
    {
        Restore();
        if (layoutHook != IntPtr.Zero) Native.UnhookWinEvent(layoutHook);
        layoutHook = observedList = IntPtr.Zero;
    }

    private void Restore()
    {
        if (expectedRegion != IntPtr.Zero) DeleteObject(expectedRegion);
        expectedRegion = IntPtr.Zero;
        if (observedList != IntPtr.Zero) ResetRegion(observedList);
    }

    public void Dispose()
    {
        disposed = true;
        StopWatching();
    }

    private bool RegionMatches()
    {
        if (expectedRegion == IntPtr.Zero || GetProp(observedList, RegionOwner) == IntPtr.Zero) return false;
        IntPtr actual = CreateRectRgn(0, 0, 0, 0);
        if (actual == IntPtr.Zero) return false;
        try { return GetWindowRgn(observedList, actual) != 0 && EqualRgn(actual, expectedRegion); }
        finally { DeleteObject(actual); }
    }

    private bool ApplyRegion(IntPtr list, Rectangle bounds, List<Rectangle> holes)
    {
        if (holes.Count == 0) { Restore(); return true; }
        bool owned = GetProp(list, RegionOwner) != IntPtr.Zero;
        IntPtr scratch = CreateRectRgn(0, 0, 0, 0);
        IntPtr region = CreateRectRgn(0, 0, bounds.Width, bounds.Height);
        try
        {
            if (scratch == IntPtr.Zero || region == IntPtr.Zero || !owned && GetWindowRgn(list, scratch) != 0)
                return false;
            foreach (var area in holes)
                if (!SetRectRgn(scratch, area.Left, area.Top, area.Right, area.Bottom) ||
                    CombineRgn(region, region, scratch, 4) == 0) return false;

            if (expectedRegion != IntPtr.Zero && EqualRgn(expectedRegion, region) && RegionMatches()) return true;
            if (CombineRgn(scratch, region, IntPtr.Zero, 5) == 0) return false; // RGN_COPY
            if (!owned && !SetProp(list, RegionOwner, new IntPtr(1))) return false;
            if (SetWindowRgn(list, region, true) == 0)
            {
                if (!owned) RemoveProp(list, RegionOwner);
                return false;
            }
            region = IntPtr.Zero; // Windows owns it after SetWindowRgn succeeds.
            if (expectedRegion != IntPtr.Zero) DeleteObject(expectedRegion);
            expectedRegion = scratch;
            scratch = IntPtr.Zero;
            return RegionMatches();
        }
        finally
        {
            if (region != IntPtr.Zero) DeleteObject(region);
            if (scratch != IntPtr.Zero) DeleteObject(scratch);
        }
    }

    internal static void ResetRegion(IntPtr list)
    {
        if (GetProp(list, RegionOwner) != IntPtr.Zero && SetWindowRgn(list, IntPtr.Zero, true) != 0)
            RemoveProp(list, RegionOwner);
    }

    private static void WithView(Action<IShellView, IntPtr> action)
    {
        object? shell = null, windows = null, desktop = null, browser = null, view = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!);
            windows = ((dynamic)shell!).Windows();
            int desktopHandle = 0;
            object location = 0, root = 0;
            desktop = ((dynamic)windows).FindWindowSW(ref location, ref root, 8, out desktopHandle, 1);
            if (desktop is not IServiceProvider services) return;
            var browserId = new Guid("000214E2-0000-0000-C000-000000000046");
            if (services.QueryService(new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), browserId, out browser) != 0 ||
                browser is not IShellBrowser shellBrowser || shellBrowser.QueryActiveShellView(out view) != 0 ||
                view is not IShellView shellView || shellView.GetWindow(out var handle) != 0)
                return;
            IntPtr list = Native.FindWindowEx(handle, IntPtr.Zero, "SysListView32", null);
            if (list != IntPtr.Zero) action(shellView, list);
        }
        catch (COMException) { } // Explorer can restart while its desktop view is being queried.
        catch (RuntimeBinderException) { } // The desktop window can disappear between automation calls.
        finally
        {
            foreach (var value in new[] { view, browser, desktop, windows, shell })
                if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool SHGetPathFromIDListEx(
        IntPtr id, StringBuilder path, uint capacity, uint flags);
    [DllImport("gdi32.dll")] private static extern bool EqualRgn(IntPtr first, IntPtr second);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(IntPtr handle, uint objectId, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out object accessible);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
        Native.WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr window, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr window, string name);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool SetRectRgn(IntPtr region, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr dest, IntPtr first, IntPtr second, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr region);

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(in Guid service, in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(); void ContextSensitiveHelp(); void InsertMenusSB(); void SetMenuSB();
        void RemoveMenusSB(); void SetStatusTextSB(); void EnableModelessSB(); void TranslateAcceleratorSB();
        void BrowseObject(); void GetViewStateStream(); void GetControlWindow(); void SendControlMsg();
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr handle);
        void ContextSensitiveHelp(); void TranslateAccelerator(); void EnableModeless(); void UIActivate();
        void Refresh(); void CreateViewWindow(); void DestroyViewWindow(); void GetCurrentInfo();
        void AddPropertySheetPages(); void SaveViewState();
        [PreserveSig] int SelectItem(IntPtr id, uint flags);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        void GetCurrentViewMode(); void SetCurrentViewMode(); void GetFolder();
        [PreserveSig] int Item(int index, out IntPtr id);
        [PreserveSig] int ItemCount(uint flags, out int count);
        void Items(); void GetSelectionMarkedItem(); void GetFocusedItem();
        [PreserveSig] int GetItemPosition(IntPtr id, out Native.Point point);
    }
}
