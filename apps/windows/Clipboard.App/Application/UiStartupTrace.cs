using System.Diagnostics;
using System.Globalization;

namespace Clip;

// Opt-in isolated diagnostics only; no timers, file I/O or retained windows in production.
internal static class UiStartupTrace
{
    private static readonly string? directory = App.IsSmokeTest && App.IsUiProcess
        ? Environment.GetEnvironmentVariable("CLIP_UI_STARTUP_TRACE") : null;
    private static readonly long started = long.TryParse(Environment.GetEnvironmentVariable("CLIP_UI_START_TIMESTAMP"), out var value)
        ? value : Stopwatch.GetTimestamp();
    private static readonly HashSet<string> stages = [];

    internal static void Mark(string stage)
    {
        if(directory is null || !stages.Add(stage)) return;
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture);
        File.AppendAllText(Path.Combine(directory, $"startup-{Environment.ProcessId}.csv"), $"{stage},{elapsed}\n");
    }
}
