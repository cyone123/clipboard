namespace Clip.Lan;

public sealed record RealtimeMessage(string MessageId, string OriginDeviceId, long LogicalCounter, Change Asset, int RemainingMs);
public sealed record RealtimeRequest(bool Baseline, string? Seen, RealtimeMessage? Outbound);
public sealed record RealtimeResult(string? Latest, RealtimeMessage? Message);

/// <summary>Volatile latest-value register. Never persisted and never used as an offline outbox.</summary>
public sealed class RealtimeMailbox(Func<long>? time = null)
{
    private readonly Func<long> clock = time ?? (() => Environment.TickCount64);
    private readonly object gate = new();
    private readonly Dictionary<string, long> seen = [];
    private RealtimeMessage? latest;
    private long expires, counter;
    public string? LatestId { get { lock (gate) return latest?.MessageId; } }
    public event Action<RealtimeMessage>? Accepted;
    public void Clear() { lock (gate) { latest = null; seen.Clear(); expires = 0; } }
    public RealtimeMessage Local(string device, Change asset)
    {
        RealtimeMessage message; lock (gate) message = new(Protocol.Id(), device, Math.Max(counter, asset.LogicalCounter) + 1, asset, 15000);
        Receive(message); return message;
    }
    public bool Receive(RealtimeMessage message)
    {
        message.Asset.Validate();
        Protocol.Require(Protocol.ValidId(message.MessageId) && Protocol.ValidId(message.OriginDeviceId) && message.LogicalCounter is > 0 and <= Protocol.IntegerLimit && message.RemainingMs is > 0 and <= 15000 && message.Asset.Kind == "upsert");
        lock (gate)
        {
            var now = clock(); foreach (var key in seen.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) seen.Remove(key);
            counter = Math.Max(counter, message.LogicalCounter);
            if (seen.ContainsKey(message.MessageId) || seen.Count >= 512) return false;
            seen[message.MessageId] = now + 15000;
            if (latest is not null && (message.LogicalCounter < latest.LogicalCounter || message.LogicalCounter == latest.LogicalCounter && string.CompareOrdinal(message.OriginDeviceId, latest.OriginDeviceId) <= 0)) return false;
            latest = message; expires = now + message.RemainingMs;
        }
        Accepted?.Invoke(message); return true;
    }
    public bool Current(string id) { lock (gate) return latest?.MessageId == id && clock() < expires; }
    public RealtimeMessage? Export(string? seenId)
    {
        lock (gate)
        {
            // Reserve the entire bounded realtime request duration at each hop.
            var remaining = expires - clock() - 3000;
            return latest is not null && latest.MessageId != seenId && remaining > 0 ? latest with { RemainingMs = (int)remaining } : null;
        }
    }
}

public static class RetrySchedule
{
    private static readonly int[] Seconds = [1, 3, 10, 30, 60];
    public static TimeSpan Delay(int failures, double jitter) => TimeSpan.FromSeconds(Seconds[Math.Clamp(failures - 1, 0, 4)] * (0.8 + Math.Clamp(jitter, 0, 1) * 0.4));
}
