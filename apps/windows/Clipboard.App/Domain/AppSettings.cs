using System.Text.Json;

namespace Clip;

internal sealed record AppSettings
{
    internal const int MaxHistoryRetentionDays = 36500;
    public bool Paused { get; init; }
    public bool VisualEffects { get; init; } = true;
    public string Theme { get; init; } = "System";
    public string Hotkey { get; init; } = "V";
    public string CollectHotkey { get; init; } = "Q";
    public string NextHotkey { get; init; } = "J";
    public string BackHotkey { get; init; } = "K";
    public string QueueStartBehavior { get; init; } = "Auto";
    public string QueueCollectionMode { get; init; } = "Manual";
    public int AutoQueueIntervalSeconds { get; init; } = 30;
    public int HistoryLimit { get; init; } = 5000;
    public int HistoryRetentionDays { get; init; }
    public bool PasteImagesAsFiles { get; init; }
    public bool CaptureFiles { get; init; }
    public bool OcrEnabled { get; init; }
    public int ImageBudgetMiB { get; init; } = 1024;
    public int SingleImageMiB { get; init; } = 25;
    public string Exclusions { get; init; } = "1Password.exe\nKeePass.exe\nKeePassXC.exe\nBitwarden.exe";
    internal string Serialize() => JsonSerializer.Serialize(this);
    internal static AppSettings Load(string? json)
    {
        if (json is null) return new();
        try { return (JsonSerializer.Deserialize<AppSettings>(json) ?? new()).Validate(); }
        catch { return new(); }
    }
    internal AppSettings Validate() => this with
    {
        HistoryLimit = Math.Clamp(HistoryLimit, 1, 100000),
        HistoryRetentionDays = Math.Clamp(HistoryRetentionDays, 0, MaxHistoryRetentionDays),
        ImageBudgetMiB = Math.Clamp(ImageBudgetMiB, 1, 102400),
        SingleImageMiB = Math.Clamp(SingleImageMiB, 1, 100),
        Hotkey = Hotkey is { Length: 1 } && char.IsAsciiLetterUpper(Hotkey[0]) ? Hotkey : "V",
        CollectHotkey = ValidLetter(CollectHotkey, "Q"),
        NextHotkey = ValidLetter(NextHotkey, "J"),
        BackHotkey = ValidLetter(BackHotkey, "K"),
        QueueStartBehavior = QueueStartBehavior is "Replace" or "Append" or "Ask" ? QueueStartBehavior : "Auto",
        QueueCollectionMode = QueueCollectionMode == "Automatic" ? "Automatic" : "Manual",
        AutoQueueIntervalSeconds = Math.Clamp(AutoQueueIntervalSeconds, 1, 86400),
        Theme = Theme is "Light" or "Dark" ? Theme : "System",
        Exclusions = Exclusions ?? ""
    };
    private static string ValidLetter(string? value, string fallback) =>
        value is { Length: 1 } && char.IsAsciiLetterUpper(value[0]) ? value : fallback;
    internal string[] HotkeyLetters => new[] { Hotkey, CollectHotkey, NextHotkey, BackHotkey };
    internal bool Excludes(string? name, string? path)
    {
        var rules = Exclusions.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (rules.Length == 0) return false;
        // When the source cannot be identified, fail closed rather than bypass privacy rules.
        if (name is null) return true;
        return rules.Any(rule => rule.Contains('\\') || rule.Contains('/')
            ? path is null || string.Equals(rule, path, StringComparison.OrdinalIgnoreCase)
            : string.Equals(Path.GetFileNameWithoutExtension(rule), Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase));
    }
}
