using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Clip.Lan;

public sealed record BatchItem([property:JsonRequired] string Id, [property:JsonRequired] string Kind, [property:JsonRequired] string Path, [property:JsonRequired] long? Size);
public sealed record BatchSummary(string Id, string Digest, int Count, int Files, int Directories, long KnownBytes, int UnknownFiles, string[] Roots, string? RetryOf = null);
public sealed record BatchPage(string Id, string Digest, int Index, BatchItem[] Items);
public sealed record BatchKey(string Id, string Digest, string? Entry = null);
public sealed record BatchResult(string Id, string State = "pending", long Bytes = 0, string? Error = null, string? SavedPath = null, string? Hash = null);
public sealed record BatchInfo(BatchSummary Task, string Sender, string Recipient, long ExpiresAt, string State, BatchResult[] Results);

public static class BatchContract
{
    public const int MaxEntries = 10000, PageSize = 128, MaxDepth = 32, MaxManifestBytes = 8 * 1024 * 1024;
    public static byte[] Canonical(IEnumerable<BatchItem> items) => Protocol.Utf8(string.Join("", items.Select(x =>
        $"{x.Id}\t{x.Kind}\t{Convert.ToBase64String(Protocol.Utf8(x.Path))}\t{(x.Size is null ? "?" : x.Size.Value.ToString(CultureInfo.InvariantCulture))}\n")));

    public static void Validate(BatchItem[] items)
    {
        Protocol.Require(items.Length is > 0 and <= MaxEntries);
        var ids = new HashSet<string>();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var item in items)
        {
            Protocol.Require(Protocol.ValidId(item.Id) && ids.Add(item.Id) && item.Kind is "file" or "directory");
            Protocol.Require(item.Path is { Length: > 0 and <= 4096 } && item.Path.IsNormalized(NormalizationForm.FormC));
            var segments = item.Path.Split('/');
            Protocol.Require(segments.Length <= MaxDepth && segments.All(p => p.Length is > 0 and <= 255 && p is not ("." or "..") && !p.Any(c => char.IsControl(c) || c is '\\' or ':')));
            Protocol.Require(paths.TryAdd(item.Path, item.Kind) && item.Size is null or >= 0 && (item.Kind != "directory" || item.Size is null));
            if (item.Size is { } size) { Protocol.Require(total <= long.MaxValue - size); total += size; }
        }
        foreach (var item in items)
        {
            var parent = item.Path;
            while (parent.Contains('/'))
            {
                parent = parent[..parent.LastIndexOf('/')];
                Protocol.Require(paths.GetValueOrDefault(parent) == "directory");
            }
        }
        Protocol.Require(Canonical(items).Length <= MaxManifestBytes);
    }

    public static BatchSummary Summary(string id, BatchItem[] items, string? retryOf = null)
    {
        Validate(items);
        Protocol.Require(Protocol.ValidId(id) && (retryOf is null || Protocol.ValidId(retryOf)));
        return new(id, Protocol.Hash(Canonical(items)), items.Length, items.Count(x => x.Kind == "file"), items.Count(x => x.Kind == "directory"),
            items.Sum(x => x.Size ?? 0), items.Count(x => x.Kind == "file" && x.Size is null), items.Where(x => !x.Path.Contains('/')).Take(16).Select(x => x.Path).ToArray(), retryOf);
    }

    public static BatchItem[] Assemble(BatchSummary summary, BatchPage[] pages)
    {
        Protocol.Require(summary.Count is > 0 and <= MaxEntries && pages.Length == (summary.Count + PageSize - 1) / PageSize);
        for (var i = 0; i < pages.Length; i++)
            Protocol.Require(pages[i].Id == summary.Id && pages[i].Digest == summary.Digest && pages[i].Index == i && pages[i].Items.Length == Math.Min(PageSize, summary.Count - i * PageSize));
        var items = pages.SelectMany(x => x.Items).ToArray();
        Protocol.Require(Protocol.Encode(Summary(summary.Id, items, summary.RetryOf)) == Protocol.Encode(summary));
        return items;
    }

    public static bool Terminal(string state) => state is "saved" or "partial" or "failed" or "cancelled" or "rejected" or "expired" or "interrupted";
    public static string Aggregate(IEnumerable<BatchResult> results)
    {
        var rows = results.ToArray();
        if (rows.Any(x => x.State is "pending" or "transferring" or "delivered")) return "accepted";
        return rows.All(x => x.State == "saved") ? "saved" : rows.Any(x => x.State == "saved") ? "partial" : "failed";
    }
    public static void Authorize(BatchInfo info, BatchKey key, string peer, string action)
    {
        if (peer != info.Sender && peer != info.Recipient) throw new UnauthorizedAccessException();
        Protocol.Require(key.Id == info.Task.Id && key.Digest == info.Task.Digest);
        if (action is "accept" or "reject" or "download" or "saved")
            if (peer != info.Recipient) throw new UnauthorizedAccessException();
        if (action == "upload" && peer != info.Sender) throw new UnauthorizedAccessException();
        if (action is "download" or "upload" or "saved" or "entry-fail")
            Protocol.Require(info.State == "accepted" && key.Entry is not null && info.Results.Any(x => x.Id == key.Entry));
    }
    public static int SelectVersion(bool singleFile, long? size, bool? v2) => singleFile && size is null or <= FileTransfers.Limit ? 1 : v2 is true ? 2 : v2 is false ? -1 : 0;
}
