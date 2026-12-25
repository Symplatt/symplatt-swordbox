using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SwordBox;

internal static class SelfTest
{
    public static void Run(string root, string[] desktops)
    {
        if (!root.Contains("sandbox", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Test requires --sandbox.");
        if (Directory.EnumerateFileSystemEntries(desktops[0]).Any() ||
            Directory.EnumerateFileSystemEntries(root).Any(path => path != desktops[0]))
        {
            Environment.ExitCode = 2;
            return;
        }
        var lines = new List<string>();
        void Check(bool ok, string description) { if (!ok) throw new Exception(description); lines.Add("PASS " + description); }
        try
        {
            var store = new Storage(root, desktops);
            var box = new Box();
            var other = new Box();
            store.Config.Boxes.AddRange(new[] { box, other });
            store.PrepareCollection();
            string path = Path.Combine(desktops[0], "Notes.md");
            File.WriteAllText(path, "# Original");
            var attributes = File.GetAttributes(path);
            store.Add(box, path);
            Check(store.ItemPath(box, path) == path && File.GetAttributes(path) == attributes &&
                Directory.EnumerateFileSystemEntries(desktops[0]).SequenceEqual(new[] { path }),
                "collection preserves the original path and adds no desktop entries");
            File.WriteAllText(path, "# Edit");
            store.Transfer(box, other, new[] { path });
            Check(box.Paths.Count == 0 && other.Paths.Contains(path), "transfer changes membership only");
            store.CloseBox(other);
            Check(File.ReadAllText(path) == "# Edit",
                "closing leaves the file at its original path");
            store.ReopenBox(other);
            Check(store.ItemPath(other, path) == path, "reopening reads the same file");
            string moved = Path.Combine(desktops[0], "Moved.md");
            var beforeRename = new DesktopFile(path);
            File.Move(path, moved);
            File.WriteAllText(path, "# Uncollected same-name file");
            var reopened = new Storage(root, desktops);
            reopened.PrepareCollection();
            Check(reopened.ItemPath(reopened.Config.Boxes.Single(b => b.Id == other.Id), path) == null &&
                File.ReadAllText(path) == "# Uncollected same-name file" && File.ReadAllText(moved) == "# Edit",
                "a new same-name file stays on the desktop and is not collected");
            bool refused = false;
            try { store.RenameItem(other, beforeRename, "Unintended.md"); }
            catch (IOException) { refused = true; }
            Check(refused && store.Available().Contains(path) && !store.Collected(path) && File.Exists(path),
                "stale rows cannot rename a replacement or exclude it from the picker");
            store.TrackRename(path, moved);
            Check(store.ItemPath(other, moved) == moved && !store.Collected(path),
                "rename notifications only follow the original file");
            store.Remove(other, moved);
            Check(other.Paths.Count == 0 && File.Exists(path), "removing membership leaves the file untouched");

            string managed = Path.Combine(desktops[0], "万剑匣收纳");
            Directory.CreateDirectory(managed);
            string original = Path.Combine(desktops[0], "Migrated.md");
            string stored = Path.Combine(managed, "Migrated.md");
            File.WriteAllText(stored, "# Migrated");
            box.Paths.Add(original);
            store.Save();
            store.Journal.Add(new RecoveryItem { Path = original, StoredPath = stored, Identity = Native.Identity(stored) });
            store.Write("recovery.json", store.Journal);
            Check(store.RestoreAll().Count == 0 && File.ReadAllText(original) == "# Migrated" &&
                !Directory.Exists(managed) && box.Paths.Contains(original), "old managed file and empty storage folder are recovered");

            Directory.CreateDirectory(managed);
            File.WriteAllText(stored, "# Replacement");
            store.Journal.Add(new RecoveryItem { Path = original, StoredPath = stored, Identity = Native.Identity(original) });
            store.Write("recovery.json", store.Journal);
            store.CloseBox(box);
            store.ReopenBox(box);
            Check(store.RestoreAll().Count == 1 && File.ReadAllText(stored) == "# Replacement" &&
                File.ReadAllText(original) == "# Migrated" && store.Journal.Count == 1,
                "neither startup nor explicit recovery moves a different file at a legacy path");

            string created = store.CreateItem(box, "New.md", directory: false);
            string folder = store.CreateItem(box, "New folder", directory: true);
            Check(created == Path.Combine(desktops[0], "New.md") && File.Exists(created) &&
                folder == Path.Combine(desktops[0], "New folder") && Directory.Exists(folder),
                "explicit creation uses the original desktop directory");
            string renamed = store.RenameItem(box, new DesktopFile(created), "Renamed.md");
            Check(!File.Exists(created) && File.Exists(renamed) &&
                box.Paths.Any(path => store.ItemPath(box, path) == renamed),
                "renaming updates the file and collection membership");
            store.CloseBox(other);
            box.Name = "已保存布局";
            (box.X, box.Y, box.Width, box.Height) = (42, 76, 612, 421);
            box.ShowCreated = box.ShowType = box.GroupByType = false;
            box.Sort = "Modified";
            box.Descending = true;
            store.Config.BoxOpacity = 67;
            store.Config.BoxesHidden = true;
            store.SaveEditedBox(box);
            string primary = Path.Combine(root, "settings.json");
            string backup = Path.Combine(root, "settings.backup.json");
            byte[] saved = File.ReadAllBytes(primary);
            Check(saved.SequenceEqual(File.ReadAllBytes(backup)), "backup contains the latest completed edit");
            bool Restored()
            {
                var copy = new Storage(root, desktops);
                var active = copy.Config.Boxes.Single();
                return copy.Config.ClosedBoxes.Single().Id == other.Id && copy.Config.BoxesHidden &&
                    copy.Config.BoxOpacity == 67 && active.Name == box.Name && active.X == 42 && active.Y == 76 &&
                    BoxLayout.FromBox(active) == BoxLayout.FromBox(box) && copy.Config.NewBoxLayout == BoxLayout.FromBox(box) &&
                    copy.ItemPath(active, renamed) == renamed && copy.ItemPath(active, folder) == folder &&
                    File.ReadAllBytes(primary).SequenceEqual(saved) && File.ReadAllBytes(backup).SequenceEqual(saved);
            }
            File.WriteAllText(primary + ".tmp", "{");
            Check(Restored(), "unfinished write ignored without losing layout, visibility, sort, columns or file identities");
            File.WriteAllText(primary, "{");
            Check(Restored(), "truncated settings restored from the latest backup");
            File.Move(primary, primary + ".missing");
            Check(Restored(), "missing settings restored without creating an empty box");
            File.WriteAllText(backup, "{}");
            Check(Restored(), "healthy primary repairs an invalid backup");
            File.WriteAllText(primary, "{}");
            File.WriteAllText(backup, "[");
            bool rejected = false;
            try { _ = new Storage(root, desktops); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected && File.ReadAllText(primary) == "{}" && File.ReadAllText(backup) == "[" &&
                File.Exists(renamed) && Directory.Exists(folder), "invalid copies never replaced with empty settings");
            File.WriteAllBytes(primary, saved);
            File.WriteAllBytes(backup, saved);
            lines.Add("ALL PASSED");
        }
        catch (Exception ex) { lines.Add("FAIL " + ex); Environment.ExitCode = 1; }
        File.WriteAllLines(Path.Combine(root, "test-results.txt"), lines);
    }
}
