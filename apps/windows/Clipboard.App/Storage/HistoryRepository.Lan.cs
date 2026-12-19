using Clip.Lan;
using Microsoft.Data.Sqlite;
using System.Text;

namespace Clip;

internal sealed partial class HistoryRepository : ISyncReplica
{
    internal bool HasLanHistoryConsent { get { lock (gate) { using var db = Open(); return SyncRepository.Meta(db, null, "enabled") == "true"; } } }
    internal Change? ActiveLanAsset(string content)
    { lock (gate) { using var db = Open(); return SyncRepository.Project(db, null, content)?.Asset; } }
    internal HistoryItem? ActiveLanItem(string content)
    { lock (gate) { using var db = Open(); using var cmd = SyncRepository.Command(db, null, "SELECT * FROM items WHERE content_id=$c AND state='active'", ("$c", content)); using var r = cmd.ExecuteReader(); return r.Read() ? Read(r) : null; } }
    internal void EnableLan(string deviceId)
    {
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            if (SyncRepository.Meta(db, tx, "device") is { } previous && previous != deviceId) SyncRepository.Meta(db, tx, "seq", "0");
            SyncRepository.Meta(db, tx, "device", deviceId);
            SyncRepository.Meta(db, tx, "enabled", "true");
            var rows = new List<HistoryItem>();
            using (var cmd = SyncRepository.Command(db, tx, "SELECT * FROM items WHERE state='active' AND kind IN ('text','image')"))
            using (var reader = cmd.ExecuteReader()) while (reader.Read()) rows.Add(Read(reader));
            foreach (var row in rows)
                if (SyncRepository.Lives(db, tx, row.ContentId).Length == 0)
                    SyncRepository.LocalCapture(db, tx, row.ContentId, row.Text is null ? null : Encoding.UTF8.GetBytes(row.Text), row.LastAt, row.Mime, row.Bytes, row.Width, row.Height, row.Representation, row.Favorite);
            tx.Commit();
        }
    }
    public Dictionary<string, long> Cursors() { lock (gate) { using var db = Open(); return SyncRepository.Cursors(db); } }
    public List<Change> Changes(Dictionary<string, long> cursors) { lock (gate) { using var db = Open(); return SyncRepository.Changes(db, cursors); } }
    public void Receive(IReadOnlyList<Change> changes)
    {
        Protocol.Require(changes.Count <= 64);
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            foreach (var change in changes) SyncRepository.Apply(db, tx, change);
            foreach (var content in changes.Select(c => c.ContentId).Distinct()) MaterializeText(db, tx, content);
            tx.Commit();
        }
    }
    private static void MaterializeText(SqliteConnection db, SqliteTransaction tx, string content)
    {
        var projection = SyncRepository.Project(db, tx, content);
        if (projection is null)
        {
            using var deleted = SyncRepository.Command(db, tx, "UPDATE items SET state='deleted',text=NULL,deleted_at=$at WHERE content_id=$c AND state!='deleted'", ("$at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$c", content)); deleted.ExecuteNonQuery(); return;
        }
        using (var evicted = SyncRepository.Command(db, tx, "SELECT 1 FROM lan_evicted WHERE content=$c", ("$c", content)))
            if (evicted.ExecuteScalar() is not null)
            { if (!projection.Favorite) return; using var restore = SyncRepository.Command(db, tx, "DELETE FROM lan_evicted WHERE content=$c", ("$c", content)); restore.ExecuteNonQuery(); }
        if (!content.StartsWith("text:"))
        {
            using var favorite = SyncRepository.Command(db, tx, "UPDATE items SET favorite=$f,last_at=max(last_at,$at) WHERE content_id=$c AND state='active'", ("$f", projection.Favorite), ("$at", projection.CopiedAt), ("$c", content)); favorite.ExecuteNonQuery(); return;
        }
        byte[]? bytes;
        using (var payload = SyncRepository.Command(db, tx, "SELECT data FROM lan_payloads WHERE hash=$h", ("$h", projection.Asset.PayloadHash))) bytes = payload.ExecuteScalar() as byte[];
        if (bytes is null) return;
        using var cmd = SyncRepository.Command(db, tx, """
          INSERT INTO items(id,content_id,kind,text,first_at,last_at,favorite) VALUES($id,$c,'text',$t,$at,$at,$f)
          ON CONFLICT(content_id) WHERE state!='deleted' DO UPDATE SET text=$t,last_at=max(last_at,$at),favorite=$f,state='active';
          """, ("$id", Protocol.Id()), ("$c", content), ("$t", new UTF8Encoding(false, true).GetString(bytes)), ("$at", projection.CopiedAt), ("$f", projection.Favorite)); cmd.ExecuteNonQuery();
    }
    public byte[]? ReadPayload(string hash, long offset, int count)
    {
        Protocol.Require(Protocol.ValidHash(hash) && offset >= 0 && count is > 0 and <= Protocol.ChunkSize);
        lock (gate)
        {
            using var db = Open();
            using (var authorized = SyncRepository.Command(db, null, "SELECT 1 FROM lan_lives WHERE deleted=0 AND upsert_json IS NOT NULL AND content IN ($t,$i) LIMIT 1", ("$t", "text:" + hash), ("$i", "image:" + hash))) if (authorized.ExecuteScalar() is null) return null;
            var text = SyncRepository.Payload(db, hash);
            if (text is not null) return offset > text.Length ? null : text.Skip((int)offset).Take(count).ToArray();
            var path = Path.Combine(Path.GetDirectoryName(new SqliteConnectionStringBuilder(connectionString).DataSource)!, "blobs", hash);
            if (!File.Exists(path)) return null; using var file = File.OpenRead(path); if (offset > file.Length) return null;
            file.Position = offset; var bytes = new byte[Math.Min(count, file.Length - offset)]; file.ReadExactly(bytes); return bytes;
        }
    }
    public void StoreText(string hash, byte[] bytes)
    {
        lock (gate) { using var db = Open(); using var tx = db.BeginTransaction(); if (SyncRepository.Project(db, tx, "text:" + hash) is null) return; SyncRepository.PutPayload(db, tx, hash, bytes); MaterializeText(db, tx, "text:" + hash); tx.Commit(); }
    }
    internal void InstallLanImage(Change asset, ImportedImage image)
    {
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            InstallLanImage(db, tx, asset, image);
            tx.Commit();
        }
    }
    private static void InstallLanImage(SqliteConnection db, SqliteTransaction tx, Change asset, ImportedImage image)
    {
        var projection = SyncRepository.Project(db, tx, asset.ContentId);
        if (projection is null) return;
        using (var evicted = SyncRepository.Command(db, tx, "SELECT 1 FROM lan_evicted WHERE content=$c", ("$c", asset.ContentId))) if (evicted.ExecuteScalar() is not null) return;
        Protocol.Require(image.Hash == asset.PayloadHash && image.Mime == asset.Mime && image.Width == asset.Width && image.Height == asset.Height && image.Bytes == asset.ByteSize);
        using var cmd = SyncRepository.Command(db, tx, """
          INSERT INTO items(id,content_id,kind,blob_id,mime,width,height,bytes,origin_format,representation,first_at,last_at,favorite)
            VALUES($id,$c,'image',$hash,$mime,$w,$h,$bytes,'LAN',$repr,$at,$at,$f)
          ON CONFLICT(content_id) WHERE state!='deleted' DO UPDATE SET blob_id=$hash,mime=$mime,width=$w,height=$h,bytes=$bytes,last_at=max(last_at,$at),favorite=$f,state='active';
          """, ("$id", Protocol.Id()), ("$c", asset.ContentId), ("$hash", image.Hash), ("$mime", image.Mime), ("$w", image.Width), ("$h", image.Height), ("$bytes", image.Bytes), ("$repr", asset.Representation), ("$at", projection.CopiedAt), ("$f", projection.Favorite)); cmd.ExecuteNonQuery();
        using var metadata = SyncRepository.Command(db, tx, """
          INSERT OR IGNORE INTO blobs VALUES($hash,$mime,$bytes,$path);
          INSERT OR IGNORE INTO image_assets(asset_id,item_id,original_blob_id,width,height,origin_format,representation)
            SELECT $asset,id,$hash,$w,$h,'LAN',$repr FROM items WHERE content_id=$c AND state='active';
          """, ("$hash", image.Hash), ("$mime", image.Mime), ("$bytes", image.Bytes), ("$path", "blobs/" + image.Hash), ("$asset", asset.Lifecycles[0]), ("$w", image.Width), ("$h", image.Height), ("$repr", asset.Representation), ("$c", asset.ContentId)); metadata.ExecuteNonQuery();
    }
    public List<Change> MissingPayloads() => Missing(64);
    public List<Change> DavMissing() => Missing(int.MaxValue);
    private List<Change> Missing(int limit)
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = SyncRepository.Command(db, null, "SELECT DISTINCT content FROM lan_lives WHERE deleted=0 AND upsert_json IS NOT NULL AND content NOT IN (SELECT content FROM lan_evicted)");
            var contents = new List<string>(); using (var r = cmd.ExecuteReader()) while (r.Read()) contents.Add(r.GetString(0));
            var result = new List<Change>();
            foreach (var content in contents)
            {
                var asset = SyncRepository.Project(db, null, content)!.Asset;
                if (ReadPayload(asset.PayloadHash!, 0, 1) is null || content.StartsWith("image:") && ActiveLanItem(content) is null) result.Add(asset);
                if (result.Count == limit) break;
            }
            return result;
        }
    }
    public List<TrustedPeer> Peers()
    {
        lock (gate) { using var db = Open(); using var cmd = SyncRepository.Command(db, null, "SELECT json FROM lan_peers"); using var r = cmd.ExecuteReader(); var list = new List<TrustedPeer>(); while (r.Read()) list.Add(Protocol.Decode<TrustedPeer>(r.GetString(0))); return list; }
    }
    public void SavePeer(TrustedPeer peer)
    { peer.Hello.Validate(); lock (gate) { Protocol.Require(Peers().Count < 16 || Peers().Any(p => p.Hello.DeviceId == peer.Hello.DeviceId)); using var db = Open(); using var cmd = SyncRepository.Command(db, null, "INSERT INTO lan_peers VALUES($id,$j) ON CONFLICT(id) DO UPDATE SET json=$j", ("$id", peer.Hello.DeviceId), ("$j", Protocol.Encode(peer))); cmd.ExecuteNonQuery(); } }
    public void RemovePeer(string id)
    { lock (gate) { using var db = Open(); using var cmd = SyncRepository.Command(db, null, "DELETE FROM lan_peers WHERE id=$id", ("$id", id)); cmd.ExecuteNonQuery(); } }
    public void Acknowledge(string id, Dictionary<string, long> cursors)
    { lock (gate) { using var db = Open(); SyncRepository.Meta(db, null, "ack:" + id, Protocol.Encode(cursors)); } }
    public void AcknowledgePayload(string id, string hash)
    {
        Protocol.Require(Protocol.ValidHash(hash));
        lock (gate) { using var db = Open(); var set = Protocol.Decode<HashSet<string>>(SyncRepository.Meta(db, null, "payload-ack:" + id) ?? "[]"); set.Add(hash); SyncRepository.Meta(db, null, "payload-ack:" + id, Protocol.Encode(set)); }
    }
}
