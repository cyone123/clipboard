using Microsoft.Data.Sqlite;

namespace Clip.Lan;

public sealed record SyncProjection(Change Asset, bool Favorite, long CopiedAt);

/// <summary>SQL helpers intentionally accept the caller's connection/transaction: history and outbox commit together.</summary>
public static class SyncRepository
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS lan_meta(key TEXT NOT NULL PRIMARY KEY,value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS lan_events(op_id TEXT NOT NULL PRIMARY KEY,origin TEXT NOT NULL,seq INTEGER NOT NULL,json TEXT NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS lan_event_seq ON lan_events(origin,seq);
        CREATE TABLE IF NOT EXISTS lan_lives(content TEXT NOT NULL,life TEXT NOT NULL,upsert_json TEXT,
          favorite INTEGER NOT NULL DEFAULT 0,fav_counter INTEGER NOT NULL DEFAULT 0,fav_device TEXT NOT NULL DEFAULT '',
          deleted INTEGER NOT NULL DEFAULT 0,copied_at INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(content,life));
        CREATE TABLE IF NOT EXISTS lan_payloads(hash TEXT NOT NULL PRIMARY KEY,data BLOB NOT NULL);
        CREATE TABLE IF NOT EXISTS lan_peers(id TEXT NOT NULL PRIMARY KEY,json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS lan_evicted(content TEXT NOT NULL PRIMARY KEY);
        """;
    public static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object?)[] values)
    {
        var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value); return cmd;
    }
    public static void Initialize(SqliteConnection db) { using var cmd = Command(db, null, Schema + DavSql.Schema); cmd.ExecuteNonQuery(); }
    public static string? Meta(SqliteConnection db, SqliteTransaction? tx, string key)
    { using var cmd = Command(db, tx, "SELECT value FROM lan_meta WHERE key=$k", ("$k", key)); return cmd.ExecuteScalar() as string; }
    public static void Meta(SqliteConnection db, SqliteTransaction? tx, string key, string value)
    { using var cmd = Command(db, tx, "INSERT INTO lan_meta VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v", ("$k", key), ("$v", value)); cmd.ExecuteNonQuery(); }
    public static string[] Lives(SqliteConnection db, SqliteTransaction? tx, string content)
    {
        using var cmd = Command(db, tx, "SELECT life FROM lan_lives WHERE content=$c AND deleted=0 AND upsert_json IS NOT NULL ORDER BY life", ("$c", content));
        using var r = cmd.ExecuteReader(); var list = new List<string>(); while (r.Read()) list.Add(r.GetString(0)); return list.ToArray();
    }
    public static Change Next(SqliteConnection db, SqliteTransaction tx, string kind, string content, string[] lives, long at,
        bool favorite = false, string? hash = null, long size = 0, string? mime = null, int w = 0, int h = 0, string? representation = null)
    {
        var device = Meta(db, tx, "device") ?? throw new InvalidOperationException("Sync identity not initialized");
        var seq = long.Parse(Meta(db, tx, "seq") ?? "0") + 1; var counter = long.Parse(Meta(db, tx, "counter") ?? "0") + 1;
        Meta(db, tx, "seq", Protocol.Number(seq)); Meta(db, tx, "counter", Protocol.Number(counter));
        var change = new Change(1, Protocol.Id(), device, seq, counter, kind, content, lives, at, favorite, hash, size, mime, w, h, representation);
        Apply(db, tx, change); return change;
    }
    public static void LocalCapture(SqliteConnection db, SqliteTransaction tx, string content, byte[]? text, long at,
        string? mime = null, long size = 0, int w = 0, int h = 0, string representation = "original", bool favorite = false)
    {
        if (Meta(db, tx, "enabled") != "true") return;
        using (var evict = Command(db, tx, "DELETE FROM lan_evicted WHERE content=$c", ("$c", content))) evict.ExecuteNonQuery();
        var lives = Lives(db, tx, content);
        if (text is not null) PutPayload(db, tx, content[(content.IndexOf(':') + 1)..], text);
        if (lives.Length > 0)
        { foreach (var chunk in lives.Chunk(256)) Next(db, tx, "touch", content, chunk, at); }
        else Next(db, tx, "upsert", content, [Protocol.Id()], at, favorite, content[(content.IndexOf(':') + 1)..], text?.Length ?? size, text is null ? mime : "text/plain", w, h, text is null ? representation : null);
    }
    public static void LocalProperty(SqliteConnection db, SqliteTransaction tx, string content, bool? favorite)
    {
        if (Meta(db, tx, "enabled") != "true") return;
        foreach (var lives in Lives(db, tx, content).Chunk(256)) Next(db, tx, favorite.HasValue ? "favorite" : "delete", content, lives, 0, favorite ?? false);
        if (!favorite.HasValue) PurgeDeletedPayload(db, tx, content);
    }
    public static void PutPayload(SqliteConnection db, SqliteTransaction tx, string hash, byte[] bytes)
    {
        Protocol.Require(Protocol.ValidHash(hash) && bytes.Length <= Protocol.TextLimit && Protocol.Hash(bytes) == hash);
        _ = new System.Text.UTF8Encoding(false, true).GetString(bytes);
        using var cmd = Command(db, tx, "INSERT OR IGNORE INTO lan_payloads VALUES($h,$d)", ("$h", hash), ("$d", bytes)); cmd.ExecuteNonQuery();
    }
    public static byte[]? Payload(SqliteConnection db, string hash)
    { using var cmd = Command(db, null, "SELECT data FROM lan_payloads WHERE hash=$h", ("$h", hash)); return cmd.ExecuteScalar() as byte[]; }
    public static void PurgeDeletedPayload(SqliteConnection db, SqliteTransaction tx, string content)
    {
        if (Lives(db, tx, content).Length == 0 && content.StartsWith("text:"))
        { using var cmd = Command(db, tx, "DELETE FROM lan_payloads WHERE hash=$h", ("$h", content[5..])); cmd.ExecuteNonQuery(); }
    }
    public static bool Apply(SqliteConnection db, SqliteTransaction tx, Change change)
    {
        change.Validate(); var json = Protocol.Encode(change);
        using (var known = Command(db, tx, "SELECT json FROM lan_events WHERE op_id=$o OR (origin=$d AND seq=$s)", ("$o", change.OpId), ("$d", change.OriginDeviceId), ("$s", change.Seq)))
        {
            using var r = known.ExecuteReader(); var found = false;
            while (r.Read()) { Protocol.Require(Protocol.Encode(Protocol.Decode<Change>(r.GetString(0))) == json); found = true; }
            if (found) return false;
        }
        using (var insert = Command(db, tx, "INSERT INTO lan_events VALUES($o,$d,$s,$j)", ("$o", change.OpId), ("$d", change.OriginDeviceId), ("$s", change.Seq), ("$j", json))) insert.ExecuteNonQuery();
        var counter = long.Parse(Meta(db, tx, "counter") ?? "0");
        if (change.LogicalCounter > counter) Meta(db, tx, "counter", Protocol.Number(change.LogicalCounter));
        foreach (var life in change.Lifecycles)
        {
            using var cmd = Command(db, tx, """
              INSERT OR IGNORE INTO lan_lives(content,life) VALUES($c,$l);
              UPDATE lan_lives SET copied_at=max(copied_at,$at),deleted=max(deleted,$deleted),upsert_json=coalesce(upsert_json,$upsert)
                WHERE content=$c AND life=$l;
              UPDATE lan_lives SET favorite=$f,fav_counter=$counter,fav_device=$d WHERE content=$c AND life=$l
                AND ($counter>fav_counter OR ($counter=fav_counter AND $d>fav_device));
              """, ("$c", change.ContentId), ("$l", life), ("$at", change.CopiedAt), ("$deleted", change.Kind == "delete" ? 1 : 0),
              ("$upsert", change.Kind == "upsert" ? json : null), ("$f", change.Favorite ? 1 : 0),
              ("$counter", change.Kind is "favorite" or "upsert" ? change.LogicalCounter : 0), ("$d", change.Kind is "favorite" or "upsert" ? change.OriginDeviceId : ""));
            cmd.ExecuteNonQuery();
        }
        if (change.Kind == "delete") PurgeDeletedPayload(db, tx, change.ContentId);
        return true;
    }
    public static SyncProjection? Project(SqliteConnection db, SqliteTransaction? tx, string content)
    {
        using var cmd = Command(db, tx, "SELECT upsert_json,favorite,copied_at,fav_counter,fav_device FROM lan_lives WHERE content=$c AND deleted=0 AND upsert_json IS NOT NULL ORDER BY fav_counter DESC,fav_device DESC,life", ("$c", content));
        using var r = cmd.ExecuteReader(); Change? asset = null; bool favorite = false; long at = 0;
        while (r.Read()) { if (asset is null) { asset = Protocol.Decode<Change>(r.GetString(0)); favorite = r.GetBoolean(1); } at = Math.Max(at, r.GetInt64(2)); }
        return asset is null ? null : new(asset, favorite, at);
    }
    public static Dictionary<string, long> Cursors(SqliteConnection db)
    {
        using var cmd = Command(db, null, "SELECT origin,seq FROM lan_events ORDER BY origin,seq"); using var r = cmd.ExecuteReader(); var cursors = new Dictionary<string, long>();
        while (r.Read()) { var origin = r.GetString(0); var seq = r.GetInt64(1); var current = cursors.GetValueOrDefault(origin); if (seq == current + 1) cursors[origin] = seq; }
        return cursors;
    }
    public static List<Change> Changes(SqliteConnection db, Dictionary<string, long> cursors)
    {
        using var cmd = Command(db, null, "SELECT origin,seq,json FROM lan_events ORDER BY seq,origin"); using var r = cmd.ExecuteReader(); var list = new List<Change>(); var bytes = 0;
        while (r.Read())
        {
            if (r.GetInt64(1) <= cursors.GetValueOrDefault(r.GetString(0))) continue;
            var json = r.GetString(2); if (list.Count >= 64 || bytes + json.Length > 262144) break;
            list.Add(Protocol.Decode<Change>(json)); bytes += json.Length;
        }
        return list;
    }
    public static HashSet<string> PinnedImages(SqliteConnection db)
    {
        var peers = new List<string>(); using (var cmd = Command(db, null, "SELECT id FROM lan_peers")) using (var r = cmd.ExecuteReader()) while (r.Read()) peers.Add(r.GetString(0));
        var davPins = DavSql.Pins(db);
        if (peers.Count == 0) return davPins;
        var acks = peers.Select(id => Protocol.Decode<HashSet<string>>(Meta(db, null, "payload-ack:" + id) ?? "[]")).ToList();
        var result = davPins;
        using var query = Command(db, null, "SELECT upsert_json FROM lan_lives WHERE content LIKE 'image:%' AND deleted=0 AND upsert_json IS NOT NULL");
        using var rows = query.ExecuteReader();
        while (rows.Read()) { var asset = Protocol.Decode<Change>(rows.GetString(0)); if (acks.Count == 0 || acks.Any(a => !a.Contains(asset.PayloadHash!))) result.Add(asset.PayloadHash!); }
        return result;
    }
}
