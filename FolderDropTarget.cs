using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using OleData = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace SwordBox;

// Forward Explorer drags to the folder's own shell drop target. Windows handles
// copy/move modifiers, conflicts and cancellation. Never delete the source here.
internal sealed class FolderDropTarget : IDisposable
{
    private readonly IDropTarget target;
    private readonly OleData data;
    private bool entered;
    internal DesktopFile Folder { get; }

    internal FolderDropTarget(DesktopFile folder, IDataObject source)
    {
        Folder = folder;
        data = source as OleData ?? new DataObject(DataFormats.FileDrop, source.GetData(DataFormats.FileDrop)!);
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(folder.Path, IntPtr.Zero, typeof(IShellItem).GUID, out var item));
        try
        {
            var handler = new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5"); // BHID_SFUIObject
            item.BindToHandler(IntPtr.Zero, handler, typeof(IDropTarget).GUID, out target);
        }
        finally { Marshal.ReleaseComObject(item); }
    }

    internal void Over(DragEventArgs e)
    {
        var point = new Native.Point { X = e.X, Y = e.Y };
        var effect = e.AllowedEffect & (DragDropEffects.Copy | DragDropEffects.Move);
        if (!entered)
        {
            target.DragEnter(data, e.KeyState, point, ref effect);
            entered = true;
        }
        else target.DragOver(e.KeyState, point, ref effect);
        e.Effect = effect;
    }

    internal void Drop(DragEventArgs e)
    {
        if (!entered || e.Effect == DragDropEffects.None) return;
        entered = false;
        var effect = e.Effect;
        target.Drop(data, e.KeyState, new Native.Point { X = e.X, Y = e.Y }, ref effect);
        e.Effect = effect;
    }

    public void Dispose()
    {
        try { if (entered) target.DragLeave(); }
        catch (COMException) { }
        finally { Marshal.ReleaseComObject(target); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, in Guid iid, out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr context, in Guid handler, in Guid iid, out IDropTarget target);
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        void DragEnter(OleData data, int keys, Native.Point point, ref DragDropEffects effect);
        void DragOver(int keys, Native.Point point, ref DragDropEffects effect);
        void DragLeave();
        void Drop(OleData data, int keys, Native.Point point, ref DragDropEffects effect);
    }
}
