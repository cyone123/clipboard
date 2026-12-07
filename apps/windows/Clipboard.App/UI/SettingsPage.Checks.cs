namespace Clip;

public sealed partial class SettingsPage
{
    internal async Task SaveAppearanceForCheckAsync(string theme, bool effects)
    {
        ThemeBox.SelectedIndex = theme == "Dark" ? 2 : theme == "Light" ? 1 : 0;
        EffectsToggle.IsOn = effects;
        await SaveAsync();
        if (IsActive) throw new InvalidOperationException("Appearance save did not return from settings");
    }

    // Called only by the isolated smoke test. A delayed accepted save must not
    // close a later visit, while reopening must reload persisted preferences/usage.
    internal static async Task CheckReuseAsync(HistoryService service, nint owner)
    {
        var original = service.Settings;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closes = 0;
        var saves = 0;
        using var page = new SettingsPage(service, owner, async value =>
        {
            saves++;
            await release.Task;
            await service.SaveSettingsAsync(value);
        }, () => closes++, () => { });
        try
        {
            page.Enter(); await page.UsageRefresh;
            var usage = page.UsageText.Text;
            page.ExclusionsBox.Text = "saved-from-earlier-visit";
            page.RetentionBox.SelectedIndex = 3;
            page.RetentionDaysBox.Value = 14;
            page.PasteImagesAsFilesToggle.IsOn = true;
            var pendingSave = page.SaveAsync();
            page.Leave();
            await service.MutateAsync(r => r.UpsertText("Settings usage refresh probe", null));
            page.Enter(); await page.UsageRefresh;
            if (page.ExclusionsBox.Text.ReplaceLineEndings("\n") != original.Exclusions.ReplaceLineEndings("\n")
                || page.UsageText.Text == usage || page.SaveButton.IsEnabled)
                throw new InvalidOperationException("Reused settings retained edits/stale usage or allowed an overlapping save");
            await page.SaveAsync(); // Accepted earlier save still owns the save slot.
            release.SetResult();
            await pendingSave;
            if (saves != 1 || closes != 0 || !page.IsActive || !page.SaveButton.IsEnabled
                || service.Settings.Exclusions != "saved-from-earlier-visit"
                || service.Settings.HistoryRetentionDays != 14 || !service.Settings.PasteImagesAsFiles)
                throw new InvalidOperationException("A save from an earlier visit affected the new visit or was lost");
            page.Leave(); page.Enter();
            if (page.ExclusionsBox.Text.ReplaceLineEndings("\n") != service.Settings.Exclusions.ReplaceLineEndings("\n")
                || page.RetentionBox.SelectedIndex != 3 || page.RetentionDaysBox.Value != 14
                || page.RetentionDaysBox.Visibility != Microsoft.UI.Xaml.Visibility.Visible || !page.PasteImagesAsFilesToggle.IsOn)
                throw new InvalidOperationException("Settings did not reload a completed save");
            await page.SaveAsync();
            if (saves != 2 || closes != 1) throw new InvalidOperationException("Current settings save failed to close normally");
            page.Dispose();
            if (!page.IsDisposed || page.IsActive || page.Content is not null)
                throw new InvalidOperationException("Settings cache was not disposed");
        }
        finally
        {
            release.TrySetResult();
            await service.SaveSettingsAsync(original);
        }
    }
}
