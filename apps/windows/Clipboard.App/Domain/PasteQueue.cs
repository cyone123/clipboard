namespace Clip;

internal sealed record PasteQueueState(string Session, string State, int Cursor, long Revision, int Count, bool HasPrevious = false)
{
    internal bool Collecting => State == "Collecting";
    internal bool Busy => State == "Pasting";
    internal bool CanPaste => State is "Ready" && Cursor < Count;
}

// Only bounded previews are retained by the queue UI. Full snapshots are loaded on demand.
public sealed record PasteQueueRow(string Id, int Position, string Title, string Detail, string Progress,
    string? BlobId, int Width, int Height, long Bytes)
{
    public bool HasImage => BlobId is not null;
    public bool IsText => !HasImage;
    private double ThumbnailScale => Math.Min(1d, Math.Min(176d / Math.Max(1, Width), 112d / Math.Max(1, Height)));
    public double ThumbnailWidth => Math.Max(1, Width * ThumbnailScale);
    public double ThumbnailHeight => Math.Max(1, Height * ThumbnailScale);
}
internal sealed record QueuePasteLease(string EntryId, long Revision, HistoryItem Item);
internal sealed record AutomaticQueueCapture(long CopiedAtMilliseconds, int IntervalSeconds);
