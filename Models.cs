using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Drawing;
using System.Text.RegularExpressions;

namespace SwordBox;

public sealed class Box
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "桌面收纳";
    public double X { get; set; } = 80;
    public double Y { get; set; } = 80;
    public double Width { get; set; } = 970;
    public double Height { get; set; } = 390;
    public List<string> Paths { get; set; } = new();
    public Dictionary<string, string> ItemIdentities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Sort { get; set; } = "Name";
    public bool Descending { get; set; }
    public bool GroupByType { get; set; } = true;
    public bool ShowModified { get; set; } = true;
    public bool ShowCreated { get; set; } = true;
    public bool ShowType { get; set; } = true;
}

public sealed class Configuration
{
    public const int MinimumOpacity = 40;
    public int Schema { get; set; } = 1;
    public int BoxOpacity { get; set; } = 80;
    public List<Box> Boxes { get; set; } = new();
    public List<Box> ClosedBoxes { get; set; } = new();
    public BoxLayout? NewBoxLayout { get; set; }
}

public sealed record BoxLayout(double Width, double Height, string Sort, bool Descending,
    bool ShowModified, bool ShowCreated, bool ShowType, bool GroupByType = true)
{
    public static BoxLayout FromBox(Box box) => new(box.Width, box.Height, box.Sort, box.Descending,
        box.ShowModified, box.ShowCreated, box.ShowType, box.GroupByType);

    public Box CreateBox() => new()
    {
        Width = Width, Height = Height, Sort = Sort, Descending = Descending,
        ShowModified = ShowModified, ShowCreated = ShowCreated, ShowType = ShowType, GroupByType = GroupByType
    };
}

public sealed class RecoveryItem
{
    public string Path { get; set; } = "";
    public int OriginalBits { get; set; }
    public string Identity { get; set; } = "";
    public string? StoredPath { get; set; }
    public string? ReturnPath { get; set; }
    public bool? StoredReady { get; set; }
}

public sealed class DesktopFile
{
    public string Path { get; }
    public string Identity { get; }
    public string Name { get; }
    public bool IsFolder { get; }
    public DateTime Modified { get; }
    public DateTime Created { get; }
    public string Type { get; }
    public Image? Icon { get; }
    public DesktopFile(string path, string? identity = null)
    {
        Path = path;
        Identity = identity ?? Native.Identity(path);
        if (Identity.Length == 0) throw new IOException("无法确认文件身份。");
        Name = System.IO.Path.GetFileName(path);
        IsFolder = Directory.Exists(path);
        FileSystemInfo info = IsFolder ? new DirectoryInfo(path) : new FileInfo(path);
        Modified = info.LastWriteTime;
        Created = info.CreationTime;
        (Type, Icon) = Native.FilePresentation(path, IsFolder);
    }
}

public sealed partial class Storage
{
    public const FileAttributes Mask = FileAttributes.Hidden | FileAttributes.System;
    public string Root { get; }
    public string[] Desktops { get; }
    public Configuration Config { get; }
    public List<RecoveryItem> Journal { get; private set; }
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public Storage(string root, string[] desktops)
    {
        Root = root;
        Desktops = desktops;
        Directory.CreateDirectory(root);
        Config = Read<Configuration>("settings.json") ?? new Configuration();
        foreach (var box in Config.Boxes.Concat(Config.ClosedBoxes))
            box.ItemIdentities = new(box.ItemIdentities, StringComparer.OrdinalIgnoreCase);
        Journal = Read<List<RecoveryItem>>("recovery.json") ?? new();
    }

    private T? Read<T>(string name)
    {
        string path = System.IO.Path.Combine(Root, name);
        if (!File.Exists(path)) return default;
        // Never replace an unreadable recovery journal with an empty one.
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
    }

    public void Write<T>(string name, T value)
    {
        string path = System.IO.Path.Combine(Root, name);
        string tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Json);
            stream.Flush(true);
        }
        File.Move(tmp, path, true);
    }

    public void Save() => Write("settings.json", Config);
    public Box CreateBox() => Config.NewBoxLayout?.CreateBox() ??
        (Config.Boxes.LastOrDefault() is Box previous ? BoxLayout.FromBox(previous).CreateBox() : new Box());

    public void SaveEditedBox(Box box)
    {
        var previous = Config.NewBoxLayout;
        Config.NewBoxLayout = BoxLayout.FromBox(box);
        try { Save(); }
        catch { Config.NewBoxLayout = previous; throw; }
    }
    public string? ItemPath(Box box, string path) =>
        box.ItemIdentities.TryGetValue(path, out var id) && id.Length > 0 && IsDesktop(path) &&
        Native.Identity(path) == id ? path : null;

    internal void RequireCurrent(Box box, DesktopFile file)
    {
        if (!Config.Boxes.Contains(box) || !box.ItemIdentities.TryGetValue(file.Path, out var id) ||
            id != file.Identity || ItemPath(box, file.Path) == null)
            throw new IOException("项目已变化，请刷新收纳盒后重新选择。");
    }
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    public bool IsDesktop(string path) => Desktops.Any(d => string.Equals(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)), d.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
    public bool Collected(string path) => Config.Boxes.Any(b => ItemPath(b, path) != null);
    public bool Tracks(string path) => Config.Boxes.Concat(Config.ClosedBoxes)
        .Any(b => b.Paths.Contains(path, StringComparer.OrdinalIgnoreCase));

    public void CloseBox(Box box) => MoveBox(box, Config.Boxes, Config.ClosedBoxes);

    public void ReopenBox(Box box)
    {
        if (!Config.ClosedBoxes.Contains(box)) return;
        var conflict = box.Paths.FirstOrDefault(path => ItemPath(box, path) != null && Collected(path));
        if (conflict != null)
            throw new IOException(Path.GetFileName(conflict) + " 已在另一个收纳盒中，请先从那里移出。");

        MoveBox(box, Config.ClosedBoxes, Config.Boxes);
    }

    private void MoveBox(Box box, List<Box> source, List<Box> target)
    {
        int index = source.IndexOf(box);
        if (index < 0) throw new InvalidOperationException("未找到收纳盒。");
        source.RemoveAt(index);
        target.Add(box);
        try { Save(); }
        catch
        {
            target.Remove(box);
            source.Insert(index, box);
            throw;
        }
    }

    public IEnumerable<string> Available()
    {
        foreach (string desktop in Desktops.Where(Directory.Exists))
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(desktop))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); } catch { continue; }
                if ((attributes & Mask) != 0 || Collected(path)) continue;
                yield return path;
            }
        }
    }

    public void PrepareCollection()
    {
        if (Config.Schema >= 2) return;
        // A path alone cannot prove that a file survived an upgrade. Keep those
        // records for explicit reselection, never bind them to a replacement.
        foreach (var box in Config.Boxes.Concat(Config.ClosedBoxes))
            foreach (string path in box.Paths)
                if (IsDesktop(path) && FindEntry(path) is { Identity.Length: > 0 } entry &&
                    Native.Identity(path) == entry.Identity)
                    box.ItemIdentities[path] = entry.Identity;
        Config.Schema = 2;
        Save();
    }

    private static string ValidateName(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') ||
            Regex.IsMatch(name.Split('.', 2)[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new IOException("请输入有效的文件或文件夹名称。");
        return name;
    }

    public string RenameItem(Box box, DesktopFile file, string name)
    {
        RequireCurrent(box, file);
        string path = file.Path;
        string target = Path.Combine(Path.GetDirectoryName(path)!, ValidateName(name));
        if (target == path) return path;
        if (!string.Equals(path, target, StringComparison.OrdinalIgnoreCase) && Exists(target))
            throw new IOException("已有同名项目。");
        Native.MoveKnownItem(path, target, file.Identity);
        TrackRename(path, target);
        return target;
    }

    public string CreateItem(Box box, string name, bool directory)
    {
        string path = Path.Combine(Desktops[0], ValidateName(name));
        if (Exists(path))
            throw new IOException("桌面或收纳盒中已有同名项目。");
        if (directory) Native.CreateNewDirectory(path);
        else using (File.Open(path, FileMode.CreateNew, FileAccess.Write)) { }
        Add(box, path);
        return path;
    }

    public void Add(Box box, string path, string? expectedIdentity = null)
    {
        path = System.IO.Path.GetFullPath(path);
        if (!IsDesktop(path)) throw new IOException("只能收纳直接位于桌面的文件或文件夹。");
        if (Collected(path)) throw new IOException("收纳盒已有同名项目，桌面文件已保留。");
        string identity = Native.Identity(path);
        if (identity.Length == 0 || expectedIdentity != null && expectedIdentity != identity)
            throw new IOException("无法确认桌面项目，请重新选择。");
        if ((File.GetAttributes(path) & Mask) != 0)
            throw new IOException("该项目原本已隐藏或标记为系统项目，未收纳。");
        ChangeMembership(new[] { box }, () => Put(box, path, identity), box);
    }

    private static void Put(Box box, string path, string identity)
    {
        RemovePath(box, path);
        box.Paths.Add(path);
        box.ItemIdentities[path] = identity;
    }

    private static void RemovePath(Box box, string path)
    {
        box.Paths.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        box.ItemIdentities.Remove(path);
    }

    public void Remove(Box box, string path) =>
        ChangeMembership(new[] { box }, () => RemovePath(box, path), box);

    private void ChangeMembership(IEnumerable<Box> affected, Action change, Box? edited = null)
    {
        var before = affected.Select(box => (Box: box, Paths: new List<string>(box.Paths),
            Ids: new Dictionary<string, string>(box.ItemIdentities, StringComparer.OrdinalIgnoreCase))).ToArray();
        if (before.Length == 0) return;
        try
        {
            change();
            if (edited == null) Save();
            else SaveEditedBox(edited);
        }
        catch
        {
            foreach (var item in before)
            {
                item.Box.Paths = item.Paths;
                item.Box.ItemIdentities = item.Ids;
            }
            throw;
        }
    }

    public void Transfer(Box source, Box target, IEnumerable<string> paths)
    {
        var selected = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var moved = source.Paths.Where(path => ItemPath(source, path) is string actual && selected.Contains(actual)).ToArray();
        if (moved.Length == 0) return;
        ChangeMembership(new[] { source, target }, () =>
        {
            foreach (var path in moved)
            {
                Put(target, path, source.ItemIdentities[path]);
                RemovePath(source, path);
            }
        }, target);
    }

    public void TrackRename(string oldPath, string newPath)
    {
        if (!IsDesktop(newPath) || !IsDesktop(oldPath) || oldPath == newPath) return;
        UpdateMembershipPaths(oldPath, newPath, Native.Identity(newPath));
    }

    private void UpdateMembershipPaths(string oldPath, string newPath, string identity, bool recovery = false)
    {
        if (identity.Length == 0) return;
        var affected = Config.Boxes.Concat(Config.ClosedBoxes).Where(box =>
            box.Paths.Contains(oldPath, StringComparer.OrdinalIgnoreCase) &&
            (box.ItemIdentities.TryGetValue(oldPath, out var id) ? id == identity : recovery)).ToArray();
        ChangeMembership(affected, () =>
        {
            foreach (var box in affected)
            {
                RemovePath(box, oldPath);
                Put(box, newPath, identity);
            }
        });
    }
}
