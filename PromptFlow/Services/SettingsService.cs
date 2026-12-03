using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using PromptFlow.Models;
using System.IO;

namespace PromptFlow.Services;

public sealed class SettingsService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly string[] TranslationTargets = ["auto", "zh-Hans", "zh-Hant", "en", "ja", "ko", "fr", "de", "es", "ru"];
    private readonly string _settingsPath;
    public AppSettings Current { get; private set; }

    public SettingsService()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlow");
        Directory.CreateDirectory(root);
        _settingsPath = Path.Combine(root, "settings.json");
        Current = Load();
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath));
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.DataDirectory)) loaded.DataDirectory = GetDefaultDataDirectory();
                    if (loaded.TranslationProvider is not ("edge" or "google" or "mymemory")) loaded.TranslationProvider = "edge";
                    if (!TranslationTargets.Contains(loaded.TranslationTarget)) loaded.TranslationTarget = "auto";
                    loaded.ShortcutFolderSlots ??= [null, null, null];
                    while (loaded.ShortcutFolderSlots.Count < 3) loaded.ShortcutFolderSlots.Add(null);
                    if (loaded.ShortcutFolderSlots.Count > 3) loaded.ShortcutFolderSlots = loaded.ShortcutFolderSlots.Take(3).ToList();
                    loaded.ShortcutFolderSlotLocks ??= [false, false, false];
                    while (loaded.ShortcutFolderSlotLocks.Count < 3) loaded.ShortcutFolderSlotLocks.Add(false);
                    if (loaded.ShortcutFolderSlotLocks.Count > 3) loaded.ShortcutFolderSlotLocks = loaded.ShortcutFolderSlotLocks.Take(3).ToList();
                    loaded.ShortcutFolderSlotDisabled ??= [false, false, false];
                    while (loaded.ShortcutFolderSlotDisabled.Count < 3) loaded.ShortcutFolderSlotDisabled.Add(false);
                    if (loaded.ShortcutFolderSlotDisabled.Count > 3) loaded.ShortcutFolderSlotDisabled = loaded.ShortcutFolderSlotDisabled.Take(3).ToList();
                    return loaded;
                }
            }
        }
        catch { }
        return new AppSettings { DataDirectory = GetDefaultDataDirectory() };
    }

    public void Save(AppSettings settings)
    {
        Current = settings;
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        SetAutoStart(settings.StartWithWindows);
    }

    public static string GetDefaultDataDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlow", "data");

    public void SetAutoStart(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key is null) return;
        if (enabled)
        {
            var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(exe)) key.SetValue("PromptFlow", $"\"{exe}\" --background");
        }
        else key.DeleteValue("PromptFlow", false);
    }
}
