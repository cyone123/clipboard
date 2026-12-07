using Clip;
using Microsoft.Data.Sqlite;

internal static class HistoryFilterChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "ClipHistoryFilters", Guid.NewGuid().ToString("N"));
        var repository = new HistoryRepository(root);
        var old = repository.UpsertText("match old", null);
        var boundary = repository.UpsertText("match boundary", null);
        var favorite = repository.UpsertText("match favorite", null);
        var image = repository.Upsert("image:filter", "image", null, "filter", "image/png", 1, 1, 4, "PNG", "original", null);
        repository.SetFavorite(new[] { favorite.Id, image.Id }, true);
        var since = new DateTimeOffset(2026, 11, 6, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "history.db")}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE items SET first_at=0,last_at=CASE WHEN id=$old THEN $since-1 WHEN id=$boundary THEN $since ELSE $since+1 END";
            cmd.Parameters.AddWithValue("$old", old.Id);
            cmd.Parameters.AddWithValue("$boundary", boundary.Id);
            cmd.Parameters.AddWithValue("$since", since);
            cmd.ExecuteNonQuery();
        }
        var recent = repository.SearchSummaries(since: since);
        check(recent.Count == 3 && recent.Any(i => i.Id == boundary.Id) && recent.All(i => i.Id != old.Id),
            "start date includes midnight and uses the last copy time rather than first capture");
        check(repository.SearchSummaries("match", "text", since: since, hideFavorites: true).Single().Id == boundary.Id,
            "search, type, date and hidden favorites combine before pagination");
        check(repository.SearchSummaries(kind: "image", favorites: true, since: since, hideFavorites: true).Single().Id == image.Id,
            "favorites page keeps type and date while ignoring history-only hidden favorites");
        var page1 = repository.SearchSummaries(since: since, limit: 2);
        var page2 = repository.SearchSummaries(since: since, limit: 2, offset: 2);
        check(page1.Count == 2 && page2.Count == 1 && page1.Concat(page2).Select(i => i.Id).SequenceEqual(recent.Select(i => i.Id)),
            "filtered pagination has stable order and no missing or repeated items");
        repository.Delete(new[] { boundary.Id });
        check(repository.SearchSummaries(since: since, hideFavorites: true).Count == 0,
            "filtered results exclude deleted items and can become empty");
        check(repository.SearchSummaries().Count == 3, "clearing filters restores older and favorite history");
    }

    internal static async Task CheckRetentionAsync(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "ClipRetention", Guid.NewGuid().ToString("N"));
        var repository = new HistoryRepository(root);
        var expired = repository.UpsertText("queued and expired", null);
        var favorite = repository.UpsertText("favorite", null);
        var recent = repository.UpsertText("recently copied", null);
        repository.SetFavorite([favorite.Id], true);
        repository.AddToQueue([expired.Id]);
        var now = DateTimeOffset.UtcNow;

        void Age(string id, int days)
        {
            using var db = new SqliteConnection($"Data Source={Path.Combine(root, "history.db")}");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE items SET first_at=0,last_at=$at WHERE id=$id";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$at", now.AddDays(-days).ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }

        Age(expired.Id, 31);
        Age(favorite.Id, 90);
        Age(recent.Id, 6);
        HistoryService OpenService() => new(new ClipboardAccess(0, () => (null, null)), repository, new ImageStore(root));
        var service = OpenService();
        await service.Ready;
        check(service.Settings.HistoryRetentionDays == 0 && repository.GetActive(expired.Id) is not null,
            "existing settings default to no age-based eviction");
        await service.SaveSettingsAsync(service.Settings with { HistoryRetentionDays = 7 });
        check(repository.GetActive(expired.Id) is null && repository.GetActive(recent.Id) is not null
            && repository.GetActive(favorite.Id)?.Favorite == true, "saving retention immediately evicts expired non-favorites by last copy time");
        check(repository.GetQueueRows().Single().Title == expired.Text, "time-based eviction preserves queue snapshots");
        Age(recent.Id, 8);
        await service.CleanExpiredHistoryAsync();
        check(repository.GetActive(recent.Id) is null, "periodic retention removes newly expired history without a new copy");
        var recaptured = repository.UpsertText(expired.Text!, null);
        check(recaptured.Id == expired.Id && repository.GetActive(expired.Id)?.Text == expired.Text,
            "recopying an evicted item refreshes its history");
        Age(recaptured.Id, 8);
        await service.DrainAsync();
        service = OpenService();
        await service.Ready;
        check(service.Settings.HistoryRetentionDays == 7 && repository.Search().Single().Id == favorite.Id,
            "retention persists across restart and startup cleanup keeps the old favorite");
        await service.DrainAsync();
    }
}
