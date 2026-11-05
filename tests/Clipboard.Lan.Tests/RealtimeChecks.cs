using Clip.Lan;

internal static class RealtimeChecks
{
    public static void Run(Action<bool, string> check)
    {
        long now = 0;
        var box = new RealtimeMailbox(() => now);
        var hash = Protocol.Hash(Protocol.Utf8("A")); var asset = new Change(1, Protocol.Id(), new string('a', 32), 1, 1, "upsert", "text:" + hash, [Protocol.Id()], 0, false, hash, 1, "text/plain");
        check(box.Export(null) is null, "realtime has no initial clipboard snapshot");
        var message = box.Local(new string('a', 32), asset);
        check(box.Export(null)!.RemainingMs == 12000 && box.Export(message.MessageId) is null, "realtime export budgets network time and suppresses seen message");
        check(!box.Receive(message), "duplicate volatile message cannot cause a write loop");
        var winner = message with { MessageId = Protocol.Id(), OriginDeviceId = new string('b', 32) };
        check(box.Receive(winner) && box.LatestId == winner.MessageId, "concurrent real-time tie resolves by device id");
        now = 15000; check(!box.Current(winner.MessageId) && box.Export(null) is null, "expired message cannot write clipboard or relay");
        box.Clear(); check(box.LatestId is null && box.Export(null) is null, "disconnect baseline drops volatile content");
        check(RetrySchedule.Delay(1, .5).TotalSeconds == 1 && RetrySchedule.Delay(2, .5).TotalSeconds == 3 && RetrySchedule.Delay(3, .5).TotalSeconds == 10 && RetrySchedule.Delay(4, .5).TotalSeconds == 30 && RetrySchedule.Delay(100, .5).TotalSeconds == 60, "retry progression is capped at sixty seconds");
    }
}
