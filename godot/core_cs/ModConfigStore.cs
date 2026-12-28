using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Lwsmf.Core;

public sealed class ModEntryDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("source_path")]
    public string SourcePath { get; set; } = "";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("order")]
    public int Order { get; set; }

    [JsonPropertyName("ignore_scripts")]
    public bool IgnoreScripts { get; set; }
}

public sealed class ModConfigFileDto
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = ModConfigStore.CurrentSchemaVersion;

    [JsonPropertyName("mods")]
    public List<ModEntryDto> Mods { get; set; } = new();
}

/// <summary>
/// AOT-safe persistence, directory synchronization, and Safe Boot marker management
/// for <c>&lt;mods_dir&gt;/mods_config.json</c>.
/// </summary>
public static class ModConfigStore
{
    public const int CurrentSchemaVersion = 1;
    public const string ConfigFileName = "mods_config.json";
    public const string SafeBootMarkerFileName = ".booting";

    private const int MaxFileNameLength = 120;
    private static readonly int[] ReadRetryDelaysMs = [15, 45, 75];

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string GetConfigPath(string modsDir) =>
        Path.Combine(modsDir, ConfigFileName);

    public static string GetSafeBootMarkerPath(string modsDir) =>
        Path.Combine(modsDir, SafeBootMarkerFileName);

    public static bool IsSafeRelativeSourcePath(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        string trimmed = sourcePath.Trim();
        if (trimmed != sourcePath)
            return false;
        if (trimmed == "." || trimmed == ".." || trimmed.StartsWith('.'))
            return false;
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':') || trimmed.Contains('\0'))
            return false;
        if (IsWindowsReservedName(trimmed))
            return false;
        return true;
    }

    public static string SanitizeModFileName(string rawName, bool requireZipExtension = false)
    {
        string leaf = (rawName ?? "").Replace('\\', '/').Trim();
        int slash = leaf.LastIndexOf('/');
        if (slash >= 0)
            leaf = leaf[(slash + 1)..];
        leaf = leaf.Trim().TrimEnd('.');

        string ext = "";
        string stem = leaf;
        if (requireZipExtension)
        {
            if (stem.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                stem = stem[..^4];
            ext = ".zip";
        }
        else if (stem.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^4];
            ext = ".zip";
        }

        var sb = new StringBuilder(stem.Length);
        foreach (char ch in stem)
        {
            if (char.IsControl(ch) || ch == '/' || ch == '\\' || ch == ':' || ch == '*'
                || ch == '?' || ch == '"' || ch == '<' || ch == '>' || ch == '|')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        string cleanStem = sb.ToString().Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(cleanStem) || IsWindowsReservedName(cleanStem))
            cleanStem = "mod";

        int maxStemLen = Math.Max(8, MaxFileNameLength - ext.Length);
        if (cleanStem.Length > maxStemLen)
            cleanStem = cleanStem[..maxStemLen].TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(cleanStem) || IsWindowsReservedName(cleanStem))
            cleanStem = "mod";

        return cleanStem + ext;
    }

    private static string SanitizeMetadataText(string value, int maxLen)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var sb = new StringBuilder(Math.Min(value.Length, maxLen));
        foreach (char ch in value)
        {
            if (sb.Length >= maxLen)
                break;
            if (char.IsControl(ch) || ch == '/' || ch == '\\')
                continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    internal static bool IsWindowsReservedName(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem))
            return false;
        int dot = stem.IndexOf('.');
        string head = (dot >= 0 ? stem[..dot] : stem).Trim();
        return WindowsReservedNames.Contains(head);
    }

    public static string MakeModId(string sourcePath)
    {
        string stem = sourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? sourcePath[..^4]
            : sourcePath;
        var sb = new StringBuilder(stem.Length);
        foreach (char ch in stem.ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_')
            {
                sb.Append(ch);
            }
            else if (ch > 127 && !char.IsWhiteSpace(ch) && !char.IsControl(ch))
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '_')
            {
                sb.Append('_');
            }
        }
        string slug = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(slug) ? "mod" : slug;
    }

    public const int MaxConfigBytes = 1 * 1024 * 1024;

    public static ModConfigFileDto Load(string modsDir) => LoadCore(modsDir, out _);

    private static ModConfigFileDto LoadCore(string modsDir, out bool parseCorrupted)
    {
        parseCorrupted = false;
        var empty = new ModConfigFileDto { SchemaVersion = CurrentSchemaVersion };
        if (string.IsNullOrWhiteSpace(modsDir))
            return empty;

        string configPath = GetConfigPath(modsDir);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using FileStream fs = RegularFileIo.OpenRead(configPath, FileShare.ReadWrite | FileShare.Delete, 8192);
                if (fs.CanSeek && fs.Length > MaxConfigBytes)
                {
                    parseCorrupted = true;
                    BackupCorruptedConfigBestEffort(configPath);
                    return empty;
                }
                using var ms = new MemoryStream(fs.CanSeek ? (int)Math.Min(fs.Length, MaxConfigBytes) : 4096);
                byte[] chunk = new byte[8192];
                long total = 0;
                int n;
                while ((n = fs.Read(chunk, 0, chunk.Length)) > 0)
                {
                    total += n;
                    if (total > MaxConfigBytes)
                    {
                        parseCorrupted = true;
                        BackupCorruptedConfigBestEffort(configPath);
                        return empty;
                    }
                    ms.Write(chunk, 0, n);
                }
                using var reader = new StreamReader(new MemoryStream(ms.GetBuffer(), 0, (int)ms.Length, writable: false), AtomicFileIo.Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                string raw = reader.ReadToEnd();
                ModConfigFileDto? parsed = JsonSerializer.Deserialize(raw, LwsmfJsonContext.Default.ModConfigFileDto);
                if (parsed == null)
                {
                    parseCorrupted = true;
                    BackupCorruptedConfigBestEffort(configPath);
                    return empty;
                }
                return Sanitize(parsed);
            }
            catch (FileNotFoundException)
            {
                return empty;
            }
            catch (DirectoryNotFoundException)
            {
                return empty;
            }
            catch (JsonException)
            {
                parseCorrupted = true;
                BackupCorruptedConfigBestEffort(configPath);
                return empty;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < ReadRetryDelaysMs.Length)
            {
                Thread.Sleep(ReadRetryDelaysMs[attempt]);
            }
        }
    }

    private static void BackupCorruptedConfigBestEffort(string configPath)
    {
        try
        {
            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            string baseBackupPath = configPath + ".corrupt." + stamp;
            for (int suffix = 0; suffix < 1000; suffix++)
            {
                string backupPath = suffix == 0
                    ? baseBackupPath
                    : baseBackupPath + "." + suffix.ToString(CultureInfo.InvariantCulture);
                try
                {
                    File.Copy(configPath, backupPath, overwrite: false);
                    return;
                }
                catch (IOException) when (File.Exists(backupPath) || Directory.Exists(backupPath))
                {
                }
                catch (UnauthorizedAccessException) when (File.Exists(backupPath) || Directory.Exists(backupPath))
                {
                }
            }
        }
        catch
        {
        }
    }

    public static bool TryLoad(string modsDir, out ModConfigFileDto config, out string error)
    {
        try
        {
            config = LoadCore(modsDir, out bool parseCorrupted);
            if (parseCorrupted)
            {
                error = "mods_config.json is corrupted or exceeds size limit";
                return false;
            }
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            config = new ModConfigFileDto { SchemaVersion = CurrentSchemaVersion };
            error = ex.Message;
            return false;
        }
    }

    public static void Save(string modsDir, ModConfigFileDto config)
    {
        if (string.IsNullOrWhiteSpace(modsDir))
            throw new ArgumentException("modsDir must not be empty.", nameof(modsDir));

        Directory.CreateDirectory(modsDir);
        ModConfigFileDto sanitized = Sanitize(config);
        string json = JsonSerializer.Serialize(sanitized, LwsmfJsonContext.Indented.ModConfigFileDto) + "\n";
        AtomicFileIo.WriteText(GetConfigPath(modsDir), json);
    }

    public static ModConfigFileDto Sanitize(ModConfigFileDto? input)
    {
        var result = new ModConfigFileDto { SchemaVersion = CurrentSchemaVersion };
        if (input?.Mods == null || input.Mods.Count == 0)
            return result;

        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var valid = new List<ModEntryDto>();

        foreach (ModEntryDto entry in input.Mods)
        {
            if (entry == null || !IsSafeRelativeSourcePath(entry.SourcePath))
                continue;
            if (!seenSources.Add(entry.SourcePath))
                continue;

            string rawId = string.IsNullOrWhiteSpace(entry.Id) ? MakeModId(entry.SourcePath) : entry.Id.Trim();
            string baseId = SanitizeMetadataText(rawId, 128);
            if (string.IsNullOrEmpty(baseId)) baseId = MakeModId(entry.SourcePath);
            string uniqueId = EnsureUniqueId(baseId, seenIds);
            string rawDisplayName = string.IsNullOrWhiteSpace(entry.Name)
                ? DefaultDisplayName(entry.SourcePath)
                : entry.Name.Trim();
            string displayName = SanitizeMetadataText(rawDisplayName, 256);
            if (string.IsNullOrEmpty(displayName)) displayName = DefaultDisplayName(entry.SourcePath);

            valid.Add(new ModEntryDto
            {
                Id = uniqueId,
                Name = displayName,
                SourcePath = entry.SourcePath,
                Enabled = entry.Enabled,
                Order = entry.Order,
                IgnoreScripts = entry.IgnoreScripts,
            });
        }

        // Preserve highest-priority first ordering while normalizing order values densely.
        valid.Sort((a, b) =>
        {
            int cmp = b.Order.CompareTo(a.Order);
            return cmp != 0 ? cmp : string.Compare(a.SourcePath, b.SourcePath, StringComparison.OrdinalIgnoreCase);
        });
        NormalizeOrdersDescending(valid);
        result.Mods = valid;
        return result;
    }

    public static ModConfigFileDto SyncWithDirectory(string modsDir, ModConfigFileDto? existing = null)
    {
        var synced = new ModConfigFileDto { SchemaVersion = CurrentSchemaVersion };
        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
            return synced;

        bool parseCorrupted = false;
        ModConfigFileDto baseCfg = existing != null
            ? Sanitize(existing)
            : Sanitize(LoadCore(modsDir, out parseCorrupted));
        var diskSources = DiscoverDiskSources(modsDir);
        var diskLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string src in diskSources)
            diskLookup[src] = src;

        var kept = new List<ModEntryDto>();
        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ModEntryDto entry in baseCfg.Mods)
        {
            if (!diskLookup.TryGetValue(entry.SourcePath, out string? actualSource))
                continue;
            if (!seenSources.Add(actualSource))
                continue;

            string uniqueId = EnsureUniqueId(string.IsNullOrWhiteSpace(entry.Id) ? MakeModId(actualSource) : entry.Id, seenIds);
            kept.Add(new ModEntryDto
            {
                Id = uniqueId,
                Name = string.IsNullOrWhiteSpace(entry.Name) ? DefaultDisplayName(actualSource) : entry.Name.Trim(),
                SourcePath = actualSource,
                Enabled = entry.Enabled,
                Order = entry.Order,
                IgnoreScripts = entry.IgnoreScripts,
            });
        }

        foreach (string src in diskSources)
        {
            if (!seenSources.Add(src))
                continue;
            string uniqueId = EnsureUniqueId(MakeModId(src), seenIds);
            kept.Add(new ModEntryDto
            {
                Id = uniqueId,
                Name = DefaultDisplayName(src),
                SourcePath = src,
                // Fail closed when mods_config.json is corrupted so previously disabled/isolated Mods are not re-activated.
                Enabled = !parseCorrupted,
                Order = 0,
                IgnoreScripts = parseCorrupted,
            });
        }

        NormalizeOrdersDescending(kept);
        synced.Mods = kept;
        return synced;
    }

    public static bool HasSafeBootMarker(string modsDir)
    {
        if (string.IsNullOrWhiteSpace(modsDir))
            return false;
        return File.Exists(GetSafeBootMarkerPath(modsDir));
    }

    public static void WriteSafeBootMarker(string modsDir)
    {
        if (string.IsNullOrWhiteSpace(modsDir))
            return;
        Directory.CreateDirectory(modsDir);
        string stamp = DateTimeOffset.UtcNow.ToString("O");
        AtomicFileIo.WriteText(GetSafeBootMarkerPath(modsDir), stamp + "\n");
    }

    public static void ClearSafeBootMarker(string modsDir)
    {
        if (string.IsNullOrWhiteSpace(modsDir))
            return;
        string path = GetSafeBootMarkerPath(modsDir);
        if (!File.Exists(path))
            return;
        int[] backoffMs = [20, 50, 100];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= backoffMs.Length)
                {
                    string leaf = Path.GetFileName(path);
                    string label = string.IsNullOrEmpty(leaf) ? "<marker>" : leaf;
                    string msg = (ex.Message ?? "I/O error").Replace(path, label, StringComparison.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(modsDir))
                        msg = msg.Replace(modsDir, "<mods>", StringComparison.OrdinalIgnoreCase);
                    Console.Error.WriteLine($"[ModConfigStore] failed to clear safe-boot marker '{label}': {msg}");
                    return;
                }
                System.Threading.Thread.Sleep(backoffMs[attempt]);
            }
        }
    }

    internal static void NormalizeOrdersDescending(List<ModEntryDto> mods)
    {
        int count = mods.Count;
        for (int i = 0; i < count; i++)
        {
            mods[i].Order = count - i;
        }
    }

    private static List<string> DiscoverDiskSources(string modsDir)
    {
        var sources = new List<string>();
        try
        {
            foreach (string entryPath in Directory.EnumerateFileSystemEntries(modsDir))
            {
                string name = Path.GetFileName(entryPath);
                if (!IsSafeRelativeSourcePath(name))
                    continue;
                try
                {
                    var entryInfo = new FileInfo(entryPath);
                    if ((entryInfo.Attributes & FileAttributes.ReparsePoint) != 0 || entryInfo.LinkTarget != null)
                        continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if (Directory.Exists(entryPath))
                {
                    sources.Add(name);
                }
                else if (File.Exists(entryPath) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    sources.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        sources.Sort(StringComparer.OrdinalIgnoreCase);
        return sources;
    }

    private static string DefaultDisplayName(string sourcePath)
    {
        return sourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? sourcePath[..^4]
            : sourcePath;
    }

    private static string EnsureUniqueId(string baseId, HashSet<string> seenIds)
    {
        string candidate = string.IsNullOrWhiteSpace(baseId) ? "mod" : baseId;
        if (seenIds.Add(candidate))
            return candidate;
        int suffix = 2;
        while (true)
        {
            string next = $"{candidate}_{suffix}";
            if (seenIds.Add(next))
                return next;
            suffix++;
        }
    }
}
