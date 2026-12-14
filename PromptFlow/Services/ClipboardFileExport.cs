using System.IO;
using System.Text;

namespace PromptFlow.Services;

/// <summary>
/// Writes an entry's text to a file so it can be pasted as an attachment instead of as
/// text. Chat inputs cap how much text they accept ("你输入的文字过长，无法发送"); a file
/// travels through their attachment path, which has no such limit.
///
/// The file is written to a per-user folder rather than %TEMP% because the clipboard
/// holds only a path: the target reads the file when the user pastes, which can happen
/// well after the export, and some targets keep the path for a while.
/// </summary>
internal static class ClipboardFileExport
{
    public const string TextExtension = ".txt";
    public const string MarkdownExtension = ".md";

    private const string FallbackName = "剪贴板文本";
    private const int MaxNameLength = 40;
    private const int MaxFiles = 200;
    private const int ScanLength = 200;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Where exported paste files live, kept for <see cref="Retention"/>.</summary>
    public static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlow", "paste");

    /// <summary>
    /// Writes <paramref name="text"/> to a file with <paramref name="extension"/> and returns
    /// its path. An existing file with the same name and the same bytes is reused so that
    /// pasting the same entry twice does not litter the folder.
    /// </summary>
    public static string Export(string text, string extension, string? nameHint = null)
        => ExportTo(DirectoryPath, text, extension, nameHint);

    /// <summary>Directory-explicit overload; the tests point it at a scratch folder.</summary>
    internal static string ExportTo(string directory, string text, string extension, string? nameHint = null)
    {
        System.IO.Directory.CreateDirectory(directory);
        var bytes = Encode(text, extension);
        var baseName = Path.GetFileNameWithoutExtension(SuggestFileName(nameHint ?? text, extension));

        for (var suffix = 1; suffix <= MaxFiles; suffix++)
        {
            var name = suffix == 1 ? baseName + extension : $"{baseName}-{suffix}{extension}";
            var path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                if (SameContent(path, bytes))
                {
                    Touch(path);
                    CleanupOldFiles(directory, DateTime.UtcNow);
                    return path;
                }
                continue;
            }

            File.WriteAllBytes(path, bytes);
            CleanupOldFiles(directory, DateTime.UtcNow);
            return path;
        }

        // Every candidate name is taken by different content; a timestamped name always fits.
        var fallback = Path.Combine(directory, $"{baseName}-{DateTime.Now:yyyyMMdd-HHmmss}{extension}");
        File.WriteAllBytes(fallback, bytes);
        CleanupOldFiles(directory, DateTime.UtcNow);
        return fallback;
    }

    /// <summary>
    /// Builds a safe file name from the entry's title: one line, no characters Windows
    /// rejects, no trailing dot, bounded length, and never a reserved device name.
    /// </summary>
    public static string SuggestFileName(string? hint, string extension)
    {
        var name = Sanitize(hint);
        return name + extension;
    }

    internal static string Sanitize(string? hint)
    {
        var line = FirstMeaningfulLine(hint);
        var builder = new StringBuilder(Math.Min(line.Length, ScanLength));
        foreach (var ch in line)
        {
            if (char.IsControl(ch) || Array.IndexOf(InvalidChars, ch) >= 0) continue;
            builder.Append(ch);
        }

        var name = CollapseWhitespace(builder.ToString()).Trim().TrimEnd('.');
        if (name.Length > MaxNameLength) name = SafeCut(name, MaxNameLength);
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0) name = FallbackName;
        if (ReservedNames.Contains(name)) name = "_" + name;
        return name;
    }

    public static void CleanupOldFiles() => CleanupOldFiles(DirectoryPath, DateTime.UtcNow);

    /// <summary>
    /// Drops files past <see cref="Retention"/> and then the oldest files beyond
    /// <see cref="MaxFiles"/>. Deleting is best effort: the clipboard may still point at a
    /// file the user has not pasted yet, and a failed delete is not worth reporting.
    /// </summary>
    internal static void CleanupOldFiles(string directory, DateTime nowUtc)
    {
        try
        {
            if (!System.IO.Directory.Exists(directory)) return;
            var info = new DirectoryInfo(directory);
            var cutoff = nowUtc - Retention;
            foreach (var file in info.GetFiles())
            {
                if (file.LastWriteTimeUtc < cutoff) TryDelete(file);
            }

            var remaining = info.GetFiles();
            if (remaining.Length <= MaxFiles) return;
            foreach (var file in remaining.OrderBy(f => f.LastWriteTimeUtc).Take(remaining.Length - MaxFiles))
                TryDelete(file);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Clipboard paste file cleanup failed. Directory={directory}; Error={ex.Message}");
        }
    }

    /// <summary>
    /// .txt carries a UTF-8 BOM so that Windows editors which still guess the code page
    /// (Excel, older Notepad, many Chinese tools) read it as UTF-8. .md is left BOM-free
    /// because Markdown tooling and static-site generators treat a leading BOM as content.
    /// GetBytes never emits the preamble, so it is prepended by hand.
    /// </summary>
    private static byte[] Encode(string text, string extension)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var body = encoding.GetBytes(text);
        if (extension == MarkdownExtension) return body;

        var preamble = encoding.GetPreamble();
        var bytes = new byte[preamble.Length + body.Length];
        preamble.CopyTo(bytes, 0);
        body.CopyTo(bytes, preamble.Length);
        return bytes;
    }

    private static bool SameContent(string path, byte[] bytes)
    {
        try
        {
            var existing = File.ReadAllBytes(path);
            return existing.AsSpan().SequenceEqual(bytes);
        }
        catch { return false; }
    }

    private static void Touch(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch { /* Best effort: only affects cleanup ordering. */ }
    }

    private static void TryDelete(FileInfo file)
    {
        try { file.Delete(); }
        catch { /* Locked by a viewer or the paste target; the next cleanup retries. */ }
    }

    private static string FirstMeaningfulLine(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return string.Empty;
        var scan = hint.Length > ScanLength ? SafeCut(hint, ScanLength) : hint;
        foreach (var line in scan.Split(['\r', '\n']))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return string.Empty;
    }

    private static string CollapseWhitespace(string value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch)) { pendingSpace = builder.Length > 0; continue; }
            if (pendingSpace) { builder.Append(' '); pendingSpace = false; }
            builder.Append(ch);
        }
        return builder.ToString();
    }

    /// <summary>Cuts without splitting a surrogate pair, which would produce an invalid name.</summary>
    private static string SafeCut(string value, int max)
    {
        if (value.Length <= max) return value;
        var length = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..length];
    }
}
