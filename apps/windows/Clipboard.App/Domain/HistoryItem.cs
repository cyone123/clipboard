namespace Clip;

public sealed record HistoryItem(string Id, string ContentId, string Kind, string? Text, string? BlobId,
    string? Mime, int Width, int Height, long Bytes, string? OriginFormat, string Representation,
    long FirstAt, long LastAt, int CopyCount, bool Favorite)
{
    public string Title => Kind == "image" ? "图片" : (Text ?? "").Replace('\r', ' ').Replace('\n', ' ');
    public string Detail => Kind == "image" ? $"{Width} × {Height} · {Mime?.Replace("image/", "").ToUpperInvariant()} · {Bytes / 1024d:0.#} KB" : $"文本 · {Text?.Length ?? 0:N0} 字符";
    public string TimeLabel => DateTimeOffset.FromUnixTimeMilliseconds(LastAt).LocalDateTime.ToString("MM-dd HH:mm");
}

internal interface IHistoryRepository
{
    HistoryItem UpsertText(string text, string? source);
    IReadOnlyList<HistoryItem> Search(string query = "", string kind = "", bool favorites = false);
}

internal interface IClipboardCapture { ClipboardPayload? Read(); }
internal interface IClipboardWriter { void WriteText(string text); }
internal sealed record ClipboardPayload(uint Sequence, string? Text, byte[]? Image = null, string? Format = null);
