using Clip.Lan;
using Microsoft.Data.Sqlite;
using static Clip.Lan.SyncRepository;

namespace Clip;

internal sealed class HistoryService
{
    internal HistoryRepository Repository { get; } = new();
    internal ImageStore Images { get; } = new();
    internal bool Paused => false;
    internal event Action? Changed;
    internal event Action<string>? ExternalCaptured;
    private readonly SemaphoreSlim serial = new(1);
    internal Task MutateAsync(Action<HistoryRepository> action)
    {
        action(Repository);
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    internal async Task InstallLanAsync(Change asset, string path, CancellationToken token)
    {
        if (asset.ContentId.StartsWith("text:"))
            Repository.StoreText(asset.PayloadHash!, await File.ReadAllBytesAsync(path, token));
        else
        {
            if (asset.ByteSize > ImageStore.MaxBytes || asset.Width * (long)asset.Height > ImageStore.MaxPixels)
                throw new InvalidDataException();
            var image = await Images.ImportAsync(await File.ReadAllBytesAsync(path, token), "LAN");
            Repository.InstallLanImage(asset, image);
        }
    }

    internal async Task Flush(bool live = false)
    {
        await serial.WaitAsync();
        try
        {
            if (!Repository.HasLanHistoryConsent) return;
            using var db = Repository.BridgeConnection();
            while (true)
            {
                using var next = Command(db, null, "SELECT seq,content,op,at,star FROM rust_out ORDER BY seq LIMIT 1");
                using var reader = next.ExecuteReader();
                if (!reader.Read()) break;
                var (seq, content, op, at, star) = (reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetBoolean(4));
                reader.Close();
                var digest = Convert.FromHexString(content.Split(':')[1]);
                byte[]? text = null;
                ImportedImage? image = null;
                if (op is "copy" or "seed" or "restore")
                {
                    using var get = Command(db, null, "SELECT coalesce(CAST(body AS BLOB),png) FROM history WHERE digest=$d AND removed=0", ("$d", digest));
                    if (get.ExecuteScalar() is byte[] bytes)
                    {
                        if (content.StartsWith("text:") && bytes.Length <= Protocol.TextLimit) text = bytes;
                        else if (content.StartsWith("image:") && bytes.Length <= ImageStore.MaxBytes)
                            image = await Images.ImportAsync(bytes, "PNG");
                    }
                }
                Repository.Export(db, seq, content, op, at, star, text, image);
                if (live && op == "copy" && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-at < 15000 && (text != null || image != null)) ExternalCaptured?.Invoke(content);
            }
            var changed = false;
            while (true)
            {
                using var next = Command(db, null, "SELECT content FROM rust_in ORDER BY rowid LIMIT 1");
                if (next.ExecuteScalar() is not string content) break;
                var item = Repository.ActiveLanItem(content);
                byte[]? png = null, thumb = null;
                if (item?.BlobId is string hash && Repository.LocalId(content) == null)
                {
                    png = item.Mime == "image/png" ? await File.ReadAllBytesAsync(Images.OriginalPath(hash))
                        : (await Images.PrepareClipboardAsync(item)).Png;
                    thumb = await File.ReadAllBytesAsync(Images.ThumbnailPath(hash));
                }
                if (!Repository.Import(db, content, item, png, thumb)) break;
                changed = true;
            }
            if (changed) Console.WriteLine("refresh");
        }
        finally { serial.Release(); }
    }
}

internal sealed partial class HistoryRepository
{
    private bool initialized;
    internal long? LocalId(string content)
    {
        using var db = Open();
        using var find = Command(db, null, "SELECT id FROM history WHERE digest=$d AND removed=0", ("$d", Convert.FromHexString(content.Split(':')[1])));
        return find.ExecuteScalar() as long?;
    }

    internal SqliteConnection BridgeConnection()
    {
        var db = Open();
        if (initialized) return db;
        using var tx = db.BeginTransaction();
        using var init = Command(db, tx, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Bridge.sql")));
        init.ExecuteNonQuery();
        tx.Commit();
        initialized = true;
        return db;
    }

    internal void Export(SqliteConnection db, long seq, string content, string op, long at, bool star, byte[]? text, ImportedImage? image)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            if (op is "delete" or "star")
                LocalProperty(db, tx, content, op == "star" ? star : null);
            else if (image != null || text != null)
                LocalCapture(db, tx, content, text, at, image?.Mime, image?.Bytes ?? 0, image?.Width ?? 0, image?.Height ?? 0, favorite: star);
            if (image != null && Project(db,tx,content)?.Asset is Change asset)
                InstallLanImage(db,tx,asset,image);
            else
                MaterializeText(db, tx, content);
            using var done = Command(db, tx, "DELETE FROM rust_out WHERE seq=$seq", ("$seq", seq));
            done.ExecuteNonQuery();
            tx.Commit();
        }
    }

    internal bool Import(SqliteConnection db, string content, HistoryItem? item, byte[]? png, byte[]? thumb)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            using var pending = Command(db, tx, "SELECT 1 FROM rust_out WHERE content=$c", ("$c", content));
            if (pending.ExecuteScalar() != null || item != ActiveLanItem(content)) return false;
            using var begin = Command(db, tx, "INSERT INTO rust_importing VALUES(1)");
            begin.ExecuteNonQuery();
            var digest = Convert.FromHexString(content.Split(':')[1]);
            if (item == null)
            {
                // A local deletion remains available to the GPUI undo action.
                using var remove = Command(db, tx, "DELETE FROM history WHERE digest=$d AND removed=0", ("$d", digest));
                remove.ExecuteNonQuery();
            }
            else
            {
                if (item.BlobId != null && png == null && LocalId(content) == null) return false;
                var title = item.Text is string body ? string.Concat(body.EnumerateRunes().Take(200)).Replace('\n',' ').Replace('\r',' ') : "图片";
                using var upsert = Command(db, tx, """
                    INSERT INTO history(digest,title,source,detail,captured,revision,favorite,thumb,body,png)
                    VALUES($d,$title,'同步',$detail,$at,(SELECT coalesce(max(revision),0)+1 FROM history),$star,$thumb,$body,$png)
                    ON CONFLICT(digest) DO UPDATE SET favorite=$star,removed=0,
                      revision=iif($at>captured,excluded.revision,revision),captured=max($at,captured)
                    """, ("$d", digest), ("$title", title), ("$detail", item.Text != null ? $"{item.Text.Length} 字符" : $"{item.Width} × {item.Height}"),
                    ("$at", item.LastAt / 1000), ("$star", item.Favorite), ("$thumb", thumb), ("$body", item.Text), ("$png", png));
                upsert.ExecuteNonQuery();
            }
            using var done = Command(db, tx, "DELETE FROM rust_importing; DELETE FROM rust_in WHERE content=$c", ("$c", content));
            done.ExecuteNonQuery();
            tx.Commit();
            return true;
        }
    }
}
