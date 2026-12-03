namespace PromptFlow.Models;

public sealed record AppSettings
{
    public bool StartWithWindows { get; set; }
    public string Hotkey { get; set; } = "Ctrl+XButton1";
    public string DataDirectory { get; set; } = string.Empty;
    public int MaxHistoryItems { get; set; } = 500;
    public bool MonitorEnabled { get; set; } = true;
    public int MaxImageBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Translation engine used by the hover preview: edge, google or mymemory.</summary>
    public string TranslationProvider { get; set; } = "edge";

    /// <summary>Translation target language; "auto" asks the preview to pick one per entry.</summary>
    public string TranslationTarget { get; set; } = "auto";
    public List<long?> ShortcutFolderSlots { get; set; } = [null, null, null];
    public List<bool> ShortcutFolderSlotLocks { get; set; } = [false, false, false];
    public List<bool> ShortcutFolderSlotDisabled { get; set; } = [false, false, false];
}
