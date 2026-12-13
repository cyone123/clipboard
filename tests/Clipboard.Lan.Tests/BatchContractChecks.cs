using Clip.Lan;
using System.Text.Json;

internal static class BatchContractChecks
{
    internal static void Run(Action<bool, string> check)
    {
        foreach (var fixture in JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures/file-transfer.v2.json"))).RootElement.EnumerateArray())
        {
            BatchItem[] items=[]; bool valid;
            try { items=Protocol.Decode<BatchItem[]>(fixture.GetProperty("items").GetRawText()); BatchContract.Validate(items); valid=true; }
            catch(Exception e) when(e is InvalidDataException or System.Text.Json.JsonException or ArgumentException) { valid=false; }
            check(valid == fixture.GetProperty("valid").GetBoolean(), "v2 " + fixture.GetProperty("name").GetString());
            if (!valid) continue;
            var summary = BatchContract.Summary(Protocol.Id(), items);
            check(summary.Digest == fixture.GetProperty("digest").GetString(), "v2 shared canonical digest");
            var pages = items.Chunk(BatchContract.PageSize).Select((page, i) => new BatchPage(summary.Id, summary.Digest, i, page)).ToArray();
            check(BatchContract.Assemble(summary, pages).SequenceEqual(items), "v2 multi-page assembly");
            bool Reject(Action action) { try { action(); return false; } catch (InvalidDataException) { return true; } }
            check(Reject(() => BatchContract.Assemble(summary, pages[..1])), "v2 missing page rejected");
            check(Reject(() => BatchContract.Assemble(summary with { Digest = new string('0', 64) }, pages)), "v2 tamper rejected");
            check(Reject(() => BatchContract.Validate(Enumerable.Range(0,10001).Select(i => new BatchItem(i.ToString("x32"),"file",i.ToString(),0)).ToArray())), "v2 entry budget");
        }
        var task = BatchContract.Summary(Protocol.Id(), [new(Protocol.Id(), "file", "a", 0)]);
        var own = Protocol.Id(); var receiver = Protocol.Id();
        var info = new BatchInfo(task, own, receiver, 0, "pending", [new(Protocol.Id())]);
        bool Denied(Action action) { try { action(); return false; } catch (Exception e) when (e is InvalidDataException or UnauthorizedAccessException) { return true; } }
        var key = new BatchKey(task.Id, task.Digest, info.Results[0].Id);
        check(Denied(() => BatchContract.Authorize(info, key, Protocol.Id(), "download")), "v2 unrelated identity denied");
        check(Denied(() => BatchContract.Authorize(info, key, receiver, "download")), "v2 unaccepted entry denied");
        foreach (var state in new[] { "expired", "cancelled", "rejected", "failed" })
            check(Denied(() => BatchContract.Authorize(info with { State = state }, key, receiver, "download")), "v2 terminal cannot stream " + state);
        check(Denied(() => BatchContract.Authorize(info with { State = "accepted" }, key with { Entry = Protocol.Id() }, receiver, "download")), "v2 foreign entry denied");
        check(Denied(() => BatchContract.Authorize(info with { State = "accepted" }, key, receiver, "upload")), "v2 wrong stream role denied");
        check(BatchContract.Aggregate([new("a", "saved"), new("b", "failed")]) == "partial", "v2 partial result");
        check(BatchContract.SelectVersion(false, 0, null) == 0 && BatchContract.SelectVersion(false, 0, false) == -1 && BatchContract.SelectVersion(false, 0, true) == 2 && BatchContract.SelectVersion(true, 1, false) == 1, "v2 version selection distinguishes unknown and legacy");
    }
}
