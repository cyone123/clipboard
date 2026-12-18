using Microsoft.Data.Sqlite;
using Clip.Lan;
using System.Security.Cryptography;
using System.Text;

namespace Clip;

internal sealed partial class HistoryRepository : IHistoryRepository
{
    internal static string DataDirectory { get; } = Environment.GetCommandLineArgs().Contains("--ui")
        ? Environment.GetEnvironmentVariable("CLIP_UI_DATA") ?? throw new InvalidOperationException("缺少后台数据目录。")
        : Environment.GetCommandLineArgs().Contains("--smoke-test")
        ? Path.Combine(Path.GetTempPath(), "ClipSmokeTest", Environment.ProcessId.ToString())
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clip");
    private readonly string connectionString;
    private readonly IDesktopPeer? remote;
    internal HistoryRepository(IDesktopPeer remote)
    {
        this.remote = remote;
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(remote.State.DataDirectory,"history.db"),
            Mode = SqliteOpenMode.ReadOnly, Pooling = true }.ToString();
    }
    private readonly object gate = new();
    // Monotonic admission time of the last successfully stored automatic external copy.
    // Intentionally not persisted: restart, mode/interval changes and restore reset grouping.
    private long? lastAutomaticCopyAt;
    private bool queueCleanupRequested;
    internal HistoryRepository(string? directory = null)
    {
        var root = directory ?? DataDirectory;
        Directory.CreateDirectory(root);
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "history.db"), Pooling = true }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version > 6) throw new InvalidOperationException("Database created by a newer application");
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS items (
              id TEXT PRIMARY KEY, content_id TEXT NOT NULL, kind TEXT NOT NULL, text TEXT,
              blob_id TEXT, mime TEXT, width INTEGER NOT NULL DEFAULT 0, height INTEGER NOT NULL DEFAULT 0,
              bytes INTEGER NOT NULL DEFAULT 0, origin_format TEXT, representation TEXT NOT NULL DEFAULT 'original',
              first_at INTEGER NOT NULL, last_at INTEGER NOT NULL,
              favorite INTEGER NOT NULL DEFAULT 0, state TEXT NOT NULL DEFAULT 'active', deleted_at INTEGER);
            CREATE UNIQUE INDEX IF NOT EXISTS ix_content_live ON items(content_id) WHERE state != 'deleted';
            CREATE INDEX IF NOT EXISTS ix_recent ON items(state, last_at DESC);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS blobs (blob_id TEXT PRIMARY KEY, mime TEXT NOT NULL, bytes INTEGER NOT NULL, local_path TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS image_assets (asset_id TEXT PRIMARY KEY,item_id TEXT UNIQUE NOT NULL,original_blob_id TEXT NOT NULL,
              compatible_blob_id TEXT,thumbnail_blob_id TEXT,width INTEGER NOT NULL,height INTEGER NOT NULL,origin_format TEXT,representation TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS image_ocr (item_id TEXT PRIMARY KEY, text TEXT NOT NULL);
            CREATE TRIGGER IF NOT EXISTS clear_image_ocr AFTER UPDATE OF state,blob_id ON items
              WHEN OLD.kind='image' AND (NEW.state<>'active' OR NEW.blob_id IS NOT OLD.blob_id)
              BEGIN
                DELETE FROM image_ocr WHERE item_id=OLD.id;
              END;
            CREATE TABLE IF NOT EXISTS paste_queue (singleton INTEGER PRIMARY KEY CHECK(singleton=1),
              session TEXT NOT NULL, state TEXT NOT NULL, cursor INTEGER NOT NULL DEFAULT 0, revision INTEGER NOT NULL DEFAULT 0);
            INSERT OR IGNORE INTO paste_queue VALUES(1,lower(hex(randomblob(16))),'Idle',0,0);
            CREATE TABLE IF NOT EXISTS queue_entries (id TEXT PRIMARY KEY, content_id TEXT NOT NULL,
              position INTEGER NOT NULL, snapshot TEXT NOT NULL, blob_id TEXT);
            CREATE INDEX IF NOT EXISTS ix_queue_position ON queue_entries(position);
            CREATE INDEX IF NOT EXISTS ix_queue_content_position ON queue_entries(content_id,position);
            CREATE TABLE IF NOT EXISTS previous_queue (singleton INTEGER PRIMARY KEY CHECK(singleton=1),cursor INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS previous_queue_entries (id TEXT PRIMARY KEY,content_id TEXT NOT NULL,
              position INTEGER NOT NULL,snapshot TEXT NOT NULL,blob_id TEXT);
            UPDATE paste_queue SET state='Ready',revision=revision+1 WHERE state='Pasting';
            """;
        command.ExecuteNonQuery();
        SyncRepository.Initialize(db);
        if (version < 5)
        {
            using var tx = db.BeginTransaction();
            command.Transaction = tx;
            command.CommandText = "SELECT count(*) FROM pragma_table_info('items') WHERE name='copy_count'";
            if (Convert.ToInt32(command.ExecuteScalar()) > 0)
            {
                command.CommandText = "ALTER TABLE items DROP COLUMN copy_count";
                command.ExecuteNonQuery();
            }
            command.CommandText = """
                DROP TABLE IF EXISTS captures;
                UPDATE queue_entries SET snapshot=json_remove(snapshot,'$.CopyCount');
                UPDATE previous_queue_entries SET snapshot=json_remove(snapshot,'$.CopyCount');
                PRAGMA user_version=5;
                """;
            command.ExecuteNonQuery(); tx.Commit();
        }
        command.Transaction = null; command.CommandText = "PRAGMA user_version=6"; command.ExecuteNonQuery();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(connectionString); db.Open(); return db; }
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal string? GetImageOcrText(string itemId)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = SyncRepository.Command(db, null, "SELECT text FROM image_ocr WHERE item_id=$id", ("$id", itemId));
            return command.ExecuteScalar() as string;
        }
    }

    // Save only if the same image is still active when inference finishes.
    internal bool SaveImageOcrText(HistoryItem image, string text)
    {
        if (remote is not null) return remote.Call<bool>("ocr.save", new OcrResult(image,text));
        lock (gate)
        {
            using var db = Open();
            using var command = SyncRepository.Command(db, null, """
                INSERT INTO image_ocr(item_id,text)
                SELECT id,$text FROM items WHERE id=$id AND kind='image' AND state='active' AND blob_id=$blob
                ON CONFLICT(item_id) DO UPDATE SET text=excluded.text
                """, ("$id", image.Id), ("$text", text), ("$blob", image.BlobId!));
            return command.ExecuteNonQuery() == 1;
        }
    }

    public HistoryItem UpsertText(string text, string? source) => Upsert("text:" + Hash(Encoding.UTF8.GetBytes(text)), "text", text, null, null, 0, 0, 0, null, "original", source);
    internal HistoryItem Upsert(string contentId, string kind, string? text, string? blobId, string? mime, int width, int height, long bytes, string? format, string representation, string? source, string? collectionSession = null, AutomaticQueueCapture? automatic = null)
    {
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cmd.CommandText = """
                INSERT INTO items(id,content_id,kind,text,blob_id,mime,width,height,bytes,origin_format,representation,first_at,last_at)
                VALUES($id,$content,$kind,$text,$blob,$mime,$w,$h,$bytes,$format,$repr,$now,$now)
                ON CONFLICT(content_id) WHERE state != 'deleted' DO UPDATE SET last_at=$now,state='active',text=excluded.text,
                  blob_id=excluded.blob_id,mime=excluded.mime,width=excluded.width,height=excluded.height,bytes=excluded.bytes
                RETURNING *;
                """;
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N")); cmd.Parameters.AddWithValue("$content", contentId);
            cmd.Parameters.AddWithValue("$kind", kind); cmd.Parameters.AddWithValue("$text", (object?)text ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$blob", (object?)blobId ?? DBNull.Value); cmd.Parameters.AddWithValue("$mime", (object?)mime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$w", width); cmd.Parameters.AddWithValue("$h", height); cmd.Parameters.AddWithValue("$bytes", bytes);
            cmd.Parameters.AddWithValue("$format", (object?)format ?? DBNull.Value); cmd.Parameters.AddWithValue("$repr", representation); cmd.Parameters.AddWithValue("$now", now);
            HistoryItem item;
            using (var reader = cmd.ExecuteReader()) { reader.Read(); item = Read(reader); }
            if (kind == "image")
            {
                using var image = db.CreateCommand(); image.Transaction = tx;
                image.CommandText = """
                  INSERT INTO blobs VALUES($hash,$mime,$bytes,$path) ON CONFLICT(blob_id) DO UPDATE SET mime=$mime,bytes=$bytes;
                  INSERT INTO image_assets(asset_id,item_id,original_blob_id,width,height,origin_format,representation)
                  VALUES($asset,$item,$hash,$w,$h,$format,$repr) ON CONFLICT(item_id) DO NOTHING;
                  """;
                image.Parameters.AddWithValue("$hash", blobId!); image.Parameters.AddWithValue("$mime", mime!); image.Parameters.AddWithValue("$bytes", bytes);
                image.Parameters.AddWithValue("$path", "blobs/" + blobId); image.Parameters.AddWithValue("$asset", Guid.NewGuid().ToString("N")); image.Parameters.AddWithValue("$item", item.Id);
                image.Parameters.AddWithValue("$w", width); image.Parameters.AddWithValue("$h", height); image.Parameters.AddWithValue("$format", format!); image.Parameters.AddWithValue("$repr", representation);
                image.ExecuteNonQuery();
            }
            if (kind == "files")
            {
                tx.Commit();
                return item;
            }
            SyncRepository.LocalCapture(db, tx, contentId, text is null ? null : Encoding.UTF8.GetBytes(text), now, mime, bytes, width, height, representation, item.Favorite);
            var queueCleanup = automatic is not null && AppendAutomatic(db, tx, item, automatic);
            if (automatic is null && collectionSession is not null) AppendCaptured(db, tx, item, collectionSession);
            tx.Commit();
            queueCleanupRequested |= queueCleanup;
            if (automatic is not null) lastAutomaticCopyAt = automatic.CopiedAtMilliseconds;
            return item;
        }
    }
    private const string TextSearchPredicate = """
        ($query='' OR instr(lower(coalesce(items.text,'')),lower($query))>0
            OR (items.kind='image' AND EXISTS (
                SELECT 1 FROM image_ocr WHERE item_id=items.id AND instr(lower(image_ocr.text),lower($query))>0
            )))
        """;

    public IReadOnlyList<HistoryItem> Search(string query = "", string kind = "", bool favorites = false, int limit = 300, int offset = 0)
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                SELECT * FROM items WHERE state='active' AND {TextSearchPredicate}
                    AND ($kind='' OR kind=$kind) AND ($favorite=0 OR favorite=1)
                ORDER BY last_at DESC,id DESC LIMIT $limit OFFSET $offset
                """;
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000)); cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
            cmd.Parameters.AddWithValue("$query", query); cmd.Parameters.AddWithValue("$kind", kind); cmd.Parameters.AddWithValue("$favorite", favorites ? 1 : 0);
            using var reader = cmd.ExecuteReader(); var items = new List<HistoryItem>(); while (reader.Read()) items.Add(Read(reader)); return items;
        }
    }
    private static HistoryItem Read(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt32(6), r.GetInt32(7), r.GetInt64(8), r.IsDBNull(9) ? null : r.GetString(9), r.GetString(10), r.GetInt64(11), r.GetInt64(12), r.GetBoolean(13));
    internal IReadOnlyList<HistorySummary> SearchSummaries(string query = "", string kind = "", bool favorites = false, int limit = 100, int offset = 0,
        long? since = null, bool hideFavorites = false)
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = db.CreateCommand();
            // Filter against the complete body in SQLite, project only a bounded preview into the UI.
            cmd.CommandText = $"""
                SELECT id,kind,substr(coalesce(text,''),1,200),length(coalesce(text,'')),blob_id,mime,
                    width,height,bytes,last_at,favorite,
                    CASE WHEN kind='files' THEN length(text)-length(replace(text,char(10),''))+1 ELSE 0 END
                FROM items WHERE state='active' AND {TextSearchPredicate}
                    AND ($kind='' OR kind=$kind) AND ($favorite=0 OR favorite=1)
                    AND ($since IS NULL OR last_at >= $since)
                    AND ($hideFavorite=0 OR favorite=0)
                ORDER BY last_at DESC,id DESC LIMIT $limit OFFSET $offset
                """;
            cmd.Parameters.AddWithValue("$query", query); cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$favorite", favorites ? 1 : 0);
            cmd.Parameters.AddWithValue("$since", (object?)since ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hideFavorite", hideFavorites && !favorites ? 1 : 0);
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000)); cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
            using var r = cmd.ExecuteReader(); var results = new List<HistorySummary>();
            while (r.Read()) results.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.GetInt32(6), r.GetInt32(7), r.GetInt64(8), r.GetInt64(9), r.GetBoolean(10), r.GetInt32(11)));
            return results;
        }
    }
    internal HistoryItem? GetActive(string id)
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT * FROM items WHERE id=$id AND state='active'";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader(); return r.Read() ? Read(r) : null;
        }
    }
    internal string? GetSetting(string key)
    {
        lock (gate) { using var db = Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT value FROM settings WHERE key=$key"; cmd.Parameters.AddWithValue("$key", key); return cmd.ExecuteScalar() as string; }
    }
    internal HashSet<string> LiveBlobHashes()
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT blob_id FROM items WHERE state='active' AND blob_id IS NOT NULL UNION SELECT blob_id FROM queue_entries WHERE blob_id IS NOT NULL UNION SELECT blob_id FROM previous_queue_entries WHERE blob_id IS NOT NULL";
            var hashes = new HashSet<string>(StringComparer.Ordinal); using (var r = cmd.ExecuteReader()) while (r.Read()) hashes.Add(r.GetString(0)); hashes.UnionWith(SyncRepository.PinnedImages(db)); return hashes;
        }
    }
    internal void SetFavorite(IEnumerable<string> ids, bool value)
    {
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            foreach (var id in ids) { using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "UPDATE items SET favorite=$value WHERE id=$id AND state='active'"; cmd.Parameters.AddWithValue("$value", value ? 1 : 0); cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery();
                using var lookup = SyncRepository.Command(db, tx, "SELECT content_id FROM items WHERE id=$id AND state='active' AND kind<>'files'", ("$id", id));
                if (lookup.ExecuteScalar() is string content) SyncRepository.LocalProperty(db, tx, content, value);
            }
            tx.Commit();
        }
    }
    internal void Delete(IEnumerable<string>? ids = null)
    {
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            foreach (var id in ids?.Distinct() ?? new string?[] { null })
            {
                using var cmd = db.CreateCommand(); cmd.Transaction = tx;
                using (var lookup = SyncRepository.Command(db, tx, "SELECT content_id FROM items WHERE state!='deleted' AND kind<>'files' AND ($id IS NULL OR id=$id)", ("$id", id)))
                {
                    var contents = new List<string>(); using (var r = lookup.ExecuteReader()) while (r.Read()) contents.Add(r.GetString(0));
                    foreach (var content in contents) SyncRepository.LocalProperty(db, tx, content, null);
                }
                cmd.CommandText = "UPDATE items SET state='deleted',deleted_at=$now,text=NULL WHERE state!='deleted' AND ($id IS NULL OR id=$id)";
                cmd.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value); cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
    internal bool EnforceLimits(int countLimit, long imageByteLimit, long? keepSince = null)
    {
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction(); using var query = db.CreateCommand(); query.Transaction = tx;
            query.CommandText = "SELECT id,kind,bytes,favorite,last_at FROM items WHERE state='active' ORDER BY last_at ASC,id ASC";
            var rows = new List<(string Id, bool Image, long Bytes, bool Favorite, long LastAt)>();
            using (var r = query.ExecuteReader()) while (r.Read()) rows.Add((r.GetString(0), r.GetString(1) == "image", r.GetInt64(2), r.GetBoolean(3), r.GetInt64(4)));
            var count = rows.Count(r => !r.Favorite); var imageBytes = rows.Where(r => r.Image).Sum(r => r.Bytes); var changed = false;
            var cutoff = keepSince ?? long.MinValue;
            foreach (var row in rows.Where(r => !r.Favorite))
            {
                if (row.LastAt >= cutoff && count <= countLimit && (!row.Image || imageBytes <= imageByteLimit)) continue;
                using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "UPDATE items SET state='evicted',text=NULL WHERE id=$id"; cmd.Parameters.AddWithValue("$id", row.Id); cmd.ExecuteNonQuery();
                using var evict = SyncRepository.Command(db, tx, "INSERT OR IGNORE INTO lan_evicted SELECT content_id FROM items WHERE id=$id AND kind<>'files'", ("$id", row.Id)); evict.ExecuteNonQuery();
                count--; if (row.Image) imageBytes -= row.Bytes; changed = true;
            }
            tx.Commit(); return changed;
        }
    }
    internal (long Total, long Favorites, long ImageBytes, long FavoriteImageBytes) Statistics()
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT count(*),coalesce(sum(favorite),0),coalesce(sum(bytes),0),coalesce(sum(CASE WHEN favorite=1 THEN bytes ELSE 0 END),0) FROM items WHERE state='active'";
            using var r = cmd.ExecuteReader(); r.Read(); return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3));
        }
    }
    internal void SetSetting(string key, string value)
    {
        if (remote is not null) { remote.Call<bool>("setting.write",new SettingWrite(key,value)); return; }
        lock (gate) { using var db = Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "INSERT INTO settings VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=$value"; cmd.Parameters.AddWithValue("$key", key); cmd.Parameters.AddWithValue("$value", value); cmd.ExecuteNonQuery(); }
    }
}
