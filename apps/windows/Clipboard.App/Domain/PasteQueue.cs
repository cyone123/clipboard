namespace Clip;

internal sealed record PasteQueueState(string Session, string State, int Cursor, long Revision, int Count, bool HasPrevious = false)
{
    internal bool Collecting => State == "Collecting";
    internal bool Busy => State == "Pasting";
    internal bool CanPaste => State is "Ready" && Cursor < Count;
}

// Only bounded previews are retained by the queue UI. Full snapshots are loaded on demand.
public sealed record PasteQueueRow(string Id, int Position, string Title, string Detail, string Progress);
internal sealed record QueuePasteLease(string EntryId, long Revision, HistoryItem Item);
internal sealed record AutomaticQueueCapture(long CopiedAtMilliseconds, int IntervalSeconds);
