using System;
using System.Runtime.InteropServices;

namespace SwordBox;

internal static class RecycleBin
{
    private const uint RecycleOnDelete = 0x00080000;
    private const uint WantNukeWarning = 0x4000;

    public static bool Send(DesktopFile file, IntPtr owner)
    {
        var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        IShellItem? item = null;
        try
        {
            operation.SetOwnerWindow(owner);
            operation.SetOperationFlags(RecycleOnDelete | WantNukeWarning);
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(file.Path, IntPtr.Zero,
                typeof(IShellItem).GUID, out item));
            operation.DeleteItem(item, IntPtr.Zero);
            if (Native.Identity(file.Path) != file.Identity)
                throw new System.IO.IOException("项目已变化，未删除。");
            operation.PerformOperations();
            return !operation.GetAnyOperationsAborted();
        }
        finally
        {
            if (item != null) Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, in Guid iid,
        out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(); void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage(); void SetProgressDialog(); void SetProperties();
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(); void ApplyPropertiesToItems();
        void RenameItem(); void RenameItems(); void MoveItem(); void MoveItems(); void CopyItem(); void CopyItems();
        void DeleteItem(IShellItem item, IntPtr sink);
        void DeleteItems(); void NewItem();
        void PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetAnyOperationsAborted();
    }
}
