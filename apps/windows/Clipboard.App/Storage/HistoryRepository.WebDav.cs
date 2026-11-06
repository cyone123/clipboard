using Clip.Lan;

namespace Clip;

internal sealed partial class HistoryRepository : IDavStore
{
    public string? DavGet(string profile,string key) { lock(gate) { using var db=Open(); return DavSql.Get(db,null,profile,key); } }
    public void DavWrite(string profile,Dictionary<string,string> values)
    { lock(gate) { using var db=Open(); using var tx=db.BeginTransaction(); foreach(var (key,value) in values) DavSql.Set(db,tx,profile,key,value); tx.Commit(); } }
    public List<DavEntry> DavEvents(long after) { lock(gate) { using var db=Open(); return DavSql.Events(db,after); } }
    public bool DavRetained(string content) => ActiveLanItem(content) is not null;
    public void DavReceive(string profile,DavBatch batch)
    {
        batch.Validate(); lock(gate) { using var db=Open(); using var tx=db.BeginTransaction();
            foreach(var record in batch.Records) SyncRepository.Apply(db,tx,record.Event);
            foreach(var content in batch.Records.Select(r=>r.Event.ContentId).Distinct()) MaterializeText(db,tx,content);
            DavSql.Set(db,tx,profile,"read:"+batch.WriterId,Protocol.Number(batch.Seq)); tx.Commit(); }
    }
}
