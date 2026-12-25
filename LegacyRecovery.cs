using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SwordBox;

// Legacy versions moved or hid files. Only --restore may apply a recovery journal.
public sealed partial class Storage
{
    private void SaveJournal() => Write("recovery.json", Journal);
    private RecoveryItem? FindEntry(string path) =>
        Journal.FirstOrDefault(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));

    private void ForgetEntry(RecoveryItem item)
    {
        Journal.Remove(item);
        try { SaveJournal(); }
        catch { Journal.Add(item); throw; }
    }

    private string? Resolve(RecoveryItem item)
    {
        if (Native.Identity(item.Path) == item.Identity) return item.Path;
        foreach (string desktop in Desktops.Where(Directory.Exists))
            foreach (string path in Directory.EnumerateFileSystemEntries(desktop))
                if (Native.Identity(path) == item.Identity) return path;
        return null;
    }

    private void Restore(RecoveryItem item)
    {
        string path = item.Path;
        if (item.Identity.Length == 0 || !IsDesktop(path))
            throw new IOException("缺少有效的原文件身份或桌面路径，恢复记录已保留。");
        if (item.StoredPath != null)
        {
            string? actual = ResolveStored(item);
            string returned = item.ReturnPath ?? path;
            if (actual != null)
            {
                returned = ReturnDestination(path, actual);
                item.ReturnPath = returned;
                SaveJournal();
                Native.MoveKnownItem(actual, returned, item.Identity);
            }
            else if (item.StoredReady == false && Native.Identity(path) == item.Identity)
            {
                ForgetEntry(item);
                return;
            }
            else if (item.ReturnPath == null || !IsDesktop(returned) || Native.Identity(returned) != item.Identity)
                throw new IOException("未找到原收纳项目，恢复记录已保留。");
            UpdateMembershipPaths(path, returned, item.Identity, recovery: true);
            ForgetEntry(item);
            return;
        }
        string? resolved = Resolve(item);
        if (resolved != null)
        {
            var attributes = File.GetAttributes(resolved);
            if (Native.Identity(resolved) != item.Identity || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("无法确认原文件，恢复记录已保留。");
            File.SetAttributes(resolved, (attributes & ~Mask) | ((FileAttributes)item.OriginalBits & Mask));
            Native.NotifyItemUpdated(resolved);
            UpdateMembershipPaths(path, resolved, item.Identity, recovery: true);
        }
        else
        {
            // Retain the recovery record if a file was moved outside the watched desktop.
            return;
        }
        ForgetEntry(item);
    }

    private static string? ResolveStored(RecoveryItem item)
    {
        string stored = item.StoredPath!;
        string folder = Path.GetDirectoryName(stored)!;
        if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return null;
        if (Native.Identity(stored) == item.Identity) return stored;
        if (item.StoredReady == false) return null;
        return Directory.EnumerateFileSystemEntries(folder).FirstOrDefault(path => Native.Identity(path) == item.Identity);
    }

    private string ReturnDestination(string original, string actual)
    {
        string parent = Path.GetDirectoryName(original)!;
        string name = Path.GetFileName(actual);
        string path = Path.Combine(parent, name);
        string extension = Directory.Exists(actual) ? "" : Path.GetExtension(name);
        string stem = name[..(name.Length - extension.Length)];
        for (int suffix = 2; Exists(path) || (Tracks(path) && !string.Equals(path, original, StringComparison.OrdinalIgnoreCase)); suffix++)
            path = Path.Combine(parent, $"{stem} ({suffix}){extension}");
        return path;
    }

    public List<string> RestoreAll()
    {
        var errors = new List<string>();
        var legacyFolders = Journal
            .Where(item => item.StoredPath != null && IsDesktop(item.Path) && item.Identity.Length > 0 &&
                Native.Identity(item.StoredPath) == item.Identity)
            .Select(item => (Folder: Path.GetDirectoryName(item.StoredPath!)!,
                Expected: Path.Combine(Path.GetDirectoryName(item.Path)!, "万剑匣收纳")))
            .Where(pair => string.Equals(pair.Folder, pair.Expected, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Folder)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(Directory.Exists)
            .ToDictionary(folder => folder, Native.Identity, StringComparer.OrdinalIgnoreCase);
        foreach (var item in Journal.ToArray())
        {
            try { Restore(item); }
            catch (Exception ex) { errors.Add(System.IO.Path.GetFileName(item.Path) + "：" + ex.Message); }
        }
        foreach (var (folder, identity) in legacyFolders)
        {
            try
            {
                if (identity.Length > 0 && !Journal.Any(item => Path.GetDirectoryName(item.StoredPath) == folder) &&
                    Native.Identity(folder) == identity &&
                    (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0 &&
                    !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch (Exception ex) { errors.Add(Path.GetFileName(folder) + "：" + ex.Message); }
        }
        return errors;
    }
}
