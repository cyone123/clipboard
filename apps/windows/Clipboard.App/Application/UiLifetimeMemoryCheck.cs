using System.Diagnostics;
using System.Text.Json;

namespace Clip;

// Opt-in isolated comparison harness. No clipboard access or diagnostic collections.
internal static class UiLifetimeMemoryCheck
{
    internal static async Task RunAsync(HistoryService service, Func<MainWindow> open, Action hide, Action shortenLifetime)
    {
        if (!App.IsSmokeTest) throw new InvalidOperationException("Isolated measurement required");
        var directory = Path.Combine(AppContext.BaseDirectory, $"memory-samples-{Environment.ProcessId}");
        Directory.CreateDirectory(directory);
        var samples = new List<object>();
        await service.Ready;
        await Phase("startup", 2500);
        await service.SaveSettingsAsync(service.Settings with { Paused = true, VisualEffects = false });
        await service.MutateAsync(repository =>
        {
            for (var index = 0; index < 100; index++) repository.UpsertText($"Memory comparison {index:D3}", null);
        });
        for (var cycle = 0; cycle <= 20; cycle++)
        {
            var clock = Stopwatch.StartNew();
            var panel = open();
            await panel.WaitForPanelReadyAsync();
            var showMilliseconds = clock.Elapsed.TotalMilliseconds;
            await Task.Delay(200);
            await panel.ExerciseLifecycleUiAsync();
            await Phase(cycle == 0 ? "first-visible" : "visible", 300, cycle, showMilliseconds);
            hide();
            await Phase(cycle == 0 ? "first-hidden-65s" : "hidden", cycle == 0 ? 65000 : 1000, cycle);
            if (cycle == 0) shortenLifetime();
        }
        await Phase("final-idle", 3000);
        await File.WriteAllTextAsync(Path.Combine(directory, "result.json"),
            JsonSerializer.Serialize(samples, new JsonSerializerOptions { WriteIndented = true }));

        async Task Phase(string phase, int milliseconds, int cycle = 0, double? showMilliseconds = null)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "phase.txt"), phase);
            await Task.Delay(milliseconds);
            using var process = Process.GetCurrentProcess();
            samples.Add(new { Phase = phase, Cycle = cycle, ShowMilliseconds = showMilliseconds,
                process.PrivateMemorySize64, process.WorkingSet64, process.HandleCount, ManagedBytes = GC.GetTotalMemory(false) });
        }
    }
}
