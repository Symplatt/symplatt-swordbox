using System;

namespace SwordBox;

internal static class DesktopIconRecovery
{
    public static void Restore()
    {
        IntPtr shell = Native.DesktopHost();
        if (shell == IntPtr.Zero) return;
        Native.GetWindowThreadProcessId(shell, out uint shellProcess);
        Native.EnumWindows((window, _) =>
        {
            Native.GetWindowThreadProcessId(window, out uint process);
            if (process != shellProcess) return true;
            var view = Native.FindWindowEx(window, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (view == IntPtr.Zero) return true;
            var list = Native.FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
            if (list != IntPtr.Zero) DesktopIcons.ResetRegion(list);
            return true;
        }, IntPtr.Zero);
    }
}
