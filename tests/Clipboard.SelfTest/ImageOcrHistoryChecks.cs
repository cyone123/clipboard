using Clip;
using Microsoft.Data.Sqlite;

internal static class ImageOcrHistoryChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "ClipOcrHistory", Guid.NewGuid().ToString("N"));
        var repo = new HistoryRepository(root);
        var image = CaptureImage(repo, 1);
        using (var db = new SqliteConnection($"Data Source={Path.Combine(root, "history.db")}"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "DROP TRIGGER clear_image_ocr; DROP TABLE image_ocr;";
            command.ExecuteNonQuery(); // Simulate reopening a database from before OCR persistence.
        }
        repo = new HistoryRepository(root);
        check(repo.GetActive(image.Id) == image && repo.GetImageOcrText(image.Id) is null,
            "existing history opens with no OCR result");

        repo.EnableLan(Guid.NewGuid().ToString("N"));
        var lanCount = repo.Changes([]).Count;
        var davCount = repo.DavEvents(0).Count;
        var text = "识别结果\n" + new string('字', 220) + "\nOCR result";
        check(repo.SaveImageOcrText(image, text), "OCR result is saved for the active image");
        repo = new HistoryRepository(root);
        check(repo.GetImageOcrText(image.Id) == text && repo.GetActive(image.Id)?.Text is null,
            "multiline OCR result survives restart independently of synced history text");
        check(repo.Changes([]).Count == lanCount && repo.DavEvents(0).Count == davCount,
            "saving OCR creates no LAN or WebDAV events");
        check(CaptureImage(repo, 1).Id == image.Id && repo.GetImageOcrText(image.Id) == text,
            "recopying an active image retains its OCR result");

        var plain = repo.UpsertText("OCR result", null);
        check(repo.SearchSummaries("识别结果").Single().Id == image.Id
            && repo.SearchSummaries("ocr RESULT", kind: "image").Single().Id == image.Id,
            "history search matches Chinese and case-insensitive English across the full OCR result");
        check(repo.Search("ocr result").Select(item => item.Id).ToHashSet().SetEquals([image.Id, plain.Id])
            && repo.SearchSummaries("ocr result", kind: "text").Single().Id == plain.Id,
            "OCR and ordinary text matches use the same search and respect the type filter");
        check(repo.SearchSummaries("ocr result", limit: 1).Single().Id
            != repo.SearchSummaries("ocr result", limit: 1, offset: 1).Single().Id,
            "OCR matches participate in history pagination");

        var blank = CaptureImage(repo, 2);
        check(repo.SaveImageOcrText(blank, "") && repo.GetImageOcrText(blank.Id) == "",
            "a completed OCR result with no text is distinguishable from a cache miss");
        repo.SetFavorite([image.Id], true);
        check(repo.SearchSummaries("ocr result", favorites: true).Single().Id == image.Id
            && repo.SearchSummaries("ocr result", hideFavorites: true).Single().Id == plain.Id,
            "OCR matches respect the favorites filters");
        repo.EnforceLimits(0, long.MaxValue);
        check(repo.GetImageOcrText(blank.Id) is null && !repo.SaveImageOcrText(blank, ""),
            "eviction removes the result and rejects an in-flight save");
        check(CaptureImage(repo, 2).Id == blank.Id && repo.GetImageOcrText(blank.Id) is null,
            "recapturing an evicted image does not restore its removed OCR result");
        repo.Delete([image.Id]);
        check(repo.GetImageOcrText(image.Id) is null && !repo.SaveImageOcrText(image, text),
            "explicit deletion clears the recognized text and rejects late saves");
        check(repo.SearchSummaries("识别结果").Count == 0, "deleted images no longer match OCR text");
    }

    private static HistoryItem CaptureImage(HistoryRepository repo, byte value)
    {
        var hash = HistoryRepository.Hash([value]);
        return repo.Upsert("image:" + hash, "image", null, hash, "image/png", 1, 1, 1, "PNG", "original", null);
    }
}
