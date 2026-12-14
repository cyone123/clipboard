namespace Clip;

public sealed record HistoryItem(string Id, string ContentId, string Kind, string? Text, string? BlobId,
    string? Mime, int Width, int Height, long Bytes, string? OriginFormat, string Representation,
    long FirstAt, long LastAt, bool Favorite)
{
    public string Title => Kind == "image" ? "图片" : (Text ?? "")[..Math.Min(Text?.Length ?? 0, 200)].Replace('\r', ' ').Replace('\n', ' ');
    public string Detail => Kind switch
    {
        "image" => $"{Width} × {Height} · {Mime?.Replace("image/", "").ToUpperInvariant()} · {Bytes / 1024d:0.#} KB",
        "files" => $"{Text!.Count(character => character == '\n') + 1:N0} 项文件或文件夹",
        _ => $"{Text?.Length ?? 0:N0} 字符"
    };
    public string TimeLabel => DateTimeOffset.FromUnixTimeMilliseconds(LastAt).LocalDateTime.ToString("MM-dd HH:mm");
}

internal interface IHistoryRepository
{
    HistoryItem UpsertText(string text, string? source);
    IReadOnlyList<HistoryItem> Search(string query = "", string kind = "", bool favorites = false, int limit = 300, int offset = 0);
}

// A list row deliberately cannot retain the full clipboard body.
public sealed record HistorySummary(string Id, string Kind, string Summary, long TextLength, string? BlobId,
    string? Mime, int Width, int Height, long Bytes, long LastAt, bool Favorite, int FileCount = 0)
{
    public string Title => Kind == "image" ? "图片" : Summary.Replace('\r', ' ').Replace('\n', ' ');
    public string Detail => Kind switch
    {
        "image" => $"{Width} × {Height} · {Mime?.Replace("image/", "").ToUpperInvariant()} · {Bytes / 1024d:0.#} KB",
        "files" => $"{FileCount:N0} 项文件或文件夹",
        _ => $"{TextLength:N0} 字符"
    };
    public string TimeLabel => DateTimeOffset.FromUnixTimeMilliseconds(LastAt).LocalDateTime.ToString("MM-dd HH:mm");
}

internal interface IClipboardCapture
{
    uint CurrentSequence { get; }
    int MaxImageBytes { get; set; }
    ClipboardPayload? Read(int maxPayloadBytes, bool captureFiles = false);
}
internal interface IClipboardWriter
{
    void WriteText(string text);
    void WriteImage(byte[] png, byte[] dib, string? filePath = null);
    void WriteFiles(IReadOnlyList<string> paths);
}
internal sealed record ClipboardPayload(uint Sequence, string? Text, byte[]? Image = null, string? Format = null, string? SourceName = null, string? SourcePath = null, string? CollectionSession = null, long CopiedAtMilliseconds = 0, string[]? FilePaths = null);
