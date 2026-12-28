using System;
using System.Text.RegularExpressions;

namespace Lwsmf.Presentation;

/// <summary>
/// Redacts host/user filesystem paths, UNC shares, and pairing credentials from diagnostic strings,
/// LastError properties, fault dialogs, and crash logs before persistence or UI display.
/// </summary>
public static class PathRedactor
{
    private static readonly (Regex Pattern, string Replacement)[] Rules =
    {
        // Windows user directories with or without spaces (slash-delimited first, then delimiter/EOL, then unslashed fallback).
        (new Regex(@"(?:\\{2,4}[?.]\\{1,2})?\b[A-Za-z]:[\\/]+Users[\\/]+[^\\/\s""'<>|,;=()\[\]{}:]+(?: +[^\\/\s""'<>|,;=()\[\]{}:]+){0,3}[\\/]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"(?:\\{2,4}[?.]\\{1,2})?\b[A-Za-z]:[\\/]+Users[\\/]+[^\\/\s""'<>|,;=()\[\]{}:]+(?: +[^\\/\s""'<>|,;=()\[\]{}:]+){0,3}(?=$|[\r\n""'<>|,;\)\]])", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>"),
        (new Regex(@"(?:\\{2,4}[?.]\\{1,2})?\b[A-Za-z]:[\\/]+Users[\\/]+[^\\/\s""'<>|,;=()\[\]{}:]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>"),
        // WSL /mnt/<drive>/Users/<user> paths.
        (new Regex(@"/mnt/[a-z]/Users/[^/\\\s""'<>|,;=()\[\]{}:]+(?: +[^/\\\s""'<>|,;=()\[\]{}:]+){0,3}/+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"/mnt/[a-z]/Users/[^/\\\s""'<>|,;=()\[\]{}:]+(?: +[^/\\\s""'<>|,;=()\[\]{}:]+){0,3}(?=$|[\r\n""'<>|,;\)\]])", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>"),
        (new Regex(@"/mnt/[a-z]/Users/[^/\\\s""'<>|,;=()\[\]{}:]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>"),
        // Windows extended UNC device paths (\\?\UNC\server\share\... and JSON-escaped variants).
        (new Regex(@"\\{2,4}[?.]\\{1,2}UNC\\{1,2}[^\\/\s""'<>|]+\\{1,2}[^\\/\s""'<>|]+(?:\\{1,2}|/)?", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<UNC_PATH>/"),
        // Windows non-Users drive paths (e.g. D:\Secret\..., JSON-escaped D:\\Secret\\..., and \\?\D:\...).
        (new Regex(@"(?:\\{2,4}[?.]\\{1,2})?\b[A-Za-z]:[\\/]+(?:[^\\/""'<>|\r\n,:;=()\[\]{}\t]+(?<!\s)[\\/]+)+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<HOST_PATH>/"),
        (new Regex(@"(?:\\{2,4}[?.]\\{1,2})?\b[A-Za-z]:[\\/]+[^\\/""'<>|\r\n,:;=()\[\]{}\t]+(?:[\\/]+[^\\/""'<>|\r\n,:;=()\[\]{}\t]+)*(?<!\s)(?=$|[\r\n""'<>|,;\)\]])", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<HOST_PATH>"),
        (new Regex(@"(?:\\{2,4}[?.]\\{1,2})?\b[A-Za-z]:[\\/]+[^\\/\s""'<>|,;=()\[\]{}:]+(?:[\\/]+[^\\/\s""'<>|,;=()\[\]{}:]+)*", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<HOST_PATH>"),
        // Windows UNC network share paths (\\server\share\... and JSON-escaped \\\\server\\share\\...).
        (new Regex(@"\\{2,4}[^\\/\s""'<>|]+\\{1,2}[^\\/\s""'<>|]+(?:\\{1,2}|/)?", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<UNC_PATH>/"),
        // POSIX/forward-slash UNC network share paths (//server/share/..., excluding scheme:// and ///).
        (new Regex(@"(?<=^|[\s""'(\[=,;])//[^/\s""'<>|:\\]+/[^/\s""'<>|:\\]+/?", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<UNC_PATH>/"),
        // macOS / Linux home paths (including /root/).
        (new Regex(@"/(?:Users|home)/[^/\\\s""'<>|,;=()\[\]{}:]+(?: +[^/\\\s""'<>|,;=()\[\]{}:]+){0,3}/+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"/(?:Users|home)/[^/\\\s""'<>|,;=()\[\]{}:]+(?: +[^/\\\s""'<>|,;=()\[\]{}:]+){0,3}(?=$|[\r\n""'<>|,;\)\]])", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>"),
        (new Regex(@"/(?:Users|home)/[^/\\\s""'<>|,;=()\[\]{}:]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>"),
        (new Regex(@"/root/", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"/root(?=$|[\s""'<>|,;\)\]])", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>"),
        // macOS external mounted volumes (/Volumes/...).
        (new Regex(@"/Volumes/[^/\\\s""'<>|,;=()\[\]{}:]+(?: +[^/\\\s""'<>|,;=()\[\]{}:]+){0,3}/+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<HOST_PATH>/"),
        (new Regex(@"/Volumes/[^/\\\s""'<>|,;=()\[\]{}:]+(?: +[^/\\\s""'<>|,;=()\[\]{}:]+){0,3}(?=$|[\r\n""'<>|,;\)\]])", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<HOST_PATH>"),
        (new Regex(@"/Volumes/[^/\\\s""'<>|,;=()\[\]{}:]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<HOST_PATH>"),
        // iOS & Android app sandbox and external storage paths.
        (new Regex(@"/(?:private/)?var/(?:mobile/)?Containers/(?:Data/Application|Shared/AppGroup|Bundle/Application)/[0-9A-Fa-f-]+/?", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"/data/user(?:_de)?/\d+/[^/\s""'<>|,;\)\]]+/?", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"/data/data/[^/\s""'<>|,;\)\]]+/?", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"/storage/emulated/\d+/?", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"/storage/[0-9A-Za-z]{4,12}(?:-[0-9A-Za-z]{4,12})+/?", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"(?:/mnt)?/sdcard/", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"(?:/mnt)?/sdcard(?=$|[\s""'<>|,;\)\]])", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>"),
        // macOS / Linux temporary sandbox folders.
        (new Regex(@"/(?:private/)?var/folders/[^/\\\s""'<>|,;=()\[\]{}:]+/[^/\\\s""'<>|,;=()\[\]{}:]+/[^/\\\s""'<>|,;=()\[\]{}:]+/?", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        // URL-encoded path separators (%2F / %5C) in user home or drive paths.
        (new Regex(@"\b[A-Za-z]:(?:%5C|%2F)+Users(?:%5C|%2F)+[^%\s""'<>|,;=()\[\]{}:]+(?:%5C|%2F)?", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        (new Regex(@"(?:%2F)(?:Users|home)(?:%2F)[^%\s""'<>|,;=()\[\]{}:]+(?:%2F)?", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "<USER_DIR>/"),
        // Credentials, LAN pairing tokens/PINs, Authorization, and Cookie headers.
        (new Regex(@"\btoken=[^&\s""'<>|;,\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "token=<REDACTED>"),
        (new Regex(@"\bpin=[^&\s""'<>|;,\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "pin=<REDACTED>"),
        (new Regex(@"(""token""\s*:\s*"")(?:\\.|[^""\\])*("")", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "$1<REDACTED>$2"),
        (new Regex(@"(""token""\s*:\s*)[^""\s,\}\]<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "$1<REDACTED>"),
        (new Regex(@"(""pin""\s*:\s*"")(?:\\.|[^""\\])*("")", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "$1<REDACTED>$2"),
        (new Regex(@"(""pin""\s*:\s*)[^""\s,\}\]<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "$1<REDACTED>"),
        (new Regex(@"\bauthorization\s*:\s*(?:bearer\s+|basic\s+|token\s+)?[^\r\n""'<>|;,\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "Authorization: <REDACTED>"),
        (new Regex(@"\bx-upload-token\s*:\s*[^\r\n""'<>|;,\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "X-Upload-Token: <REDACTED>"),
        (new Regex(@"\bx-pairing-pin\s*:\s*[^\r\n""'<>|;,\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "X-Pairing-Pin: <REDACTED>"),
        (new Regex(@"\bset-cookie\s*:\s*[^\r\n""'<>|\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "Set-Cookie: <REDACTED>"),
        (new Regex(@"\bcookie\s*:\s*[^\r\n""'<>|\)\]]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(200)), "Cookie: <REDACTED>"),
    };

    public static string Redact(string? detail)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return "";
        }

        string text = detail;
        // Replace more specific directories before USERPROFILE/HOME so nested paths collapse cleanly.
        text = RedactEnvDir(text, Environment.GetEnvironmentVariable("TEMP"));
        text = RedactEnvDir(text, Environment.GetEnvironmentVariable("TMP"));
        text = RedactEnvDir(text, Environment.GetEnvironmentVariable("LOCALAPPDATA"));
        text = RedactEnvDir(text, Environment.GetEnvironmentVariable("APPDATA"));
        text = RedactEnvDir(text, Environment.GetEnvironmentVariable("USERPROFILE"));
        text = RedactEnvDir(text, Environment.GetEnvironmentVariable("HOME"));

        foreach (var (rx, repl) in Rules)
        {
            try
            {
                text = rx.Replace(text, repl);
            }
            catch (RegexMatchTimeoutException)
            {
                return "<REDACTED_ON_TIMEOUT>";
            }
        }
        return text;
    }

    private static string RedactEnvDir(string text, string? rawEnv)
    {
        if (string.IsNullOrWhiteSpace(rawEnv))
        {
            return text;
        }
        string norm = rawEnv.Trim().Replace('\\', '/').TrimEnd('/');
        if (norm.Length < 4)
        {
            return text;
        }
        string win = norm.Replace('/', '\\');
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        text = text.Replace(norm + "/", "<USER_DIR>/", cmp);
        text = text.Replace(win + "\\", "<USER_DIR>/", cmp);
        text = text.Replace(norm, "<USER_DIR>", cmp);
        if (!string.Equals(win, norm, StringComparison.Ordinal))
        {
            text = text.Replace(win, "<USER_DIR>", cmp);
        }
        return text;
    }
}
