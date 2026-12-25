using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SwordBox;

public sealed partial class Storage
{
    private const string Primary = "settings.json";
    private const string Backup = "settings.backup.json";
    internal bool HasSavedSettings { get; private set; }

    private static Configuration ParseSettings(byte[] bytes)
    {
        var data = bytes.AsMemory();
        if (data.Span.StartsWith(System.Text.Encoding.UTF8.Preamble)) data = data[3..];
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(nameof(Configuration.Boxes), out var boxes) || boxes.ValueKind != JsonValueKind.Array)
            throw new JsonException("配置缺少收纳盒清单。");
        var config = root.Deserialize<Configuration>()!;
        if (config.ClosedBoxes == null || config.BoxOpacity is < 0 or > 100 ||
            config.Boxes.Concat(config.ClosedBoxes).Any(b => b == null || b.Paths == null ||
                b.ItemIdentities == null || b.ColumnWidths == null || b.Width <= 0 || b.Height <= 0 ||
                b.Paths.Any(string.IsNullOrWhiteSpace)))
            throw new JsonException("收纳盒配置不完整。");
        return config;
    }

    private Configuration LoadSettings()
    {
        byte[]? ReadBytes(string name)
        {
            try { return File.ReadAllBytes(Path.Combine(Root, name)); }
            catch (FileNotFoundException) { return null; }
        }

        // A complete primary wins over an older backup and any unfinished .tmp.
        // A locked file is not evidence of corruption. Do not replace it.
        var bytes = ReadBytes(Primary);
        HasSavedSettings = true;
        if (bytes != null)
        {
            try
            {
                var config = ParseSettings(bytes);
                UpdateBackup(bytes, compare: true);
                return config;
            }
            catch (JsonException) { }
        }

        var backup = ReadBytes(Backup);
        if (bytes == null && backup == null)
        {
            HasSavedSettings = false;
            return new Configuration();
        }
        Configuration restored;
        try { restored = ParseSettings(backup ?? throw new JsonException()); }
        catch (JsonException ex)
        {
            throw new InvalidDataException("无法读取收纳盒配置和备份。已保留原文件，请检查 " + Root, ex);
        }
        if (bytes != null)
            File.Copy(Path.Combine(Root, Primary), Path.Combine(Root, $"settings.invalid-{Guid.NewGuid():N}.json"));
        WriteAtomic(Primary, backup);
        return restored;
    }

    public void Save()
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(Config, Json);
        WriteAtomic(Primary, bytes);
        HasSavedSettings = true;
        UpdateBackup(bytes, compare: false);
    }

    private void UpdateBackup(byte[] bytes, bool compare)
    {
        try
        {
            string path = Path.Combine(Root, Backup);
            if (compare && File.Exists(path) && bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path))) return;
            WriteAtomic(Backup, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // The primary is already committed. Do not roll back in-memory changes
            // or discard the last readable backup. Retry on the next save/start.
            try { Program.Log(Root, ex); }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
        }
    }

    private void WriteAtomic(string name, byte[] bytes)
    {
        string path = Path.Combine(Root, name);
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        const uint replaceExisting = 1, writeThrough = 8;
        if (!MoveFileEx(temp, path, replaceExisting | writeThrough))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法保存 " + name);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);
}
