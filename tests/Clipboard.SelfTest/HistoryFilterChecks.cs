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
}
