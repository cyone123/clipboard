using Microsoft.Data.Sqlite;

namespace Clip.Lan;

public sealed record DavEntry(long Position, Change Event);
public interface IDavStore : ISyncStore
{
    string? DavGet(string profile, string key);
    void DavWrite(string profile, Dictionary<string,string> values);
    List<DavEntry> DavEvents(long after);
    void DavReceive(string profile, DavBatch batch);
    List<Change> DavMissing() => MissingPayloads();
    bool DavRetained(string content) => false;
}
public static class DavSql
{
    public const string Schema = "CREATE TABLE IF NOT EXISTS dav_state(profile TEXT NOT NULL,key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(profile,key));";
    public static string? Get(SqliteConnection db, SqliteTransaction? tx, string profile, string key)
    { using var cmd=SyncRepository.Command(db,tx,"SELECT value FROM dav_state WHERE profile=$p AND key=$k",("$p",profile),("$k",key)); return cmd.ExecuteScalar() as string; }
    public static void Set(SqliteConnection db, SqliteTransaction tx, string profile, string key, string value)
    { using var cmd=SyncRepository.Command(db,tx,"INSERT INTO dav_state VALUES($p,$k,$v) ON CONFLICT(profile,key) DO UPDATE SET value=$v",("$p",profile),("$k",key),("$v",value)); cmd.ExecuteNonQuery(); }
    public static List<DavEntry> Events(SqliteConnection db,long after)
    {
        using var cmd=SyncRepository.Command(db,null,"SELECT rowid,json FROM lan_events WHERE rowid>$p ORDER BY rowid LIMIT 64",("$p",after)); using var reader=cmd.ExecuteReader();
        var list=new List<DavEntry>(); var bytes=0;
        while(reader.Read()) { var json=reader.GetString(1); var length=Protocol.Utf8(json).Length+64; if(bytes+length>250000) break; bytes+=length; list.Add(new(reader.GetInt64(0),Protocol.Decode<Change>(json))); }
        return list;
    }
    public static HashSet<string> Pins(SqliteConnection db)
    {
        using var cmd=SyncRepository.Command(db,null,"SELECT upsert_json FROM lan_lives WHERE deleted=0 AND content LIKE 'image:%' AND upsert_json IS NOT NULL AND EXISTS (SELECT 1 FROM dav_state p WHERE p.key='export' AND p.value='true' AND NOT EXISTS (SELECT 1 FROM dav_state a WHERE a.profile=p.profile AND a.key='ack:'||substr(lan_lives.content,7) AND a.value='true'))");
        using var reader=cmd.ExecuteReader(); var result=new HashSet<string>(); while(reader.Read()) result.Add(Protocol.Decode<Change>(reader.GetString(0)).PayloadHash!); return result;
    }
}
public enum SyncChannel { Off, Lan, WebDav }
public sealed class SyncCoordinator(Func<SyncChannel,Task> stop,Func<SyncChannel,Task> start,Action<SyncChannel> persist,SyncChannel initial=SyncChannel.Off)
{
    private readonly SemaphoreSlim serial=new(1,1);
    public SyncChannel Channel { get; private set; }=initial;
    public async Task Select(SyncChannel next)
    {
        await serial.WaitAsync(); try { if(next==Channel) return; await stop(Channel); Channel=SyncChannel.Off; persist(Channel); await start(next); Channel=next; persist(next); } finally { serial.Release(); }
    }
}
