using Clip.Lan;
namespace Clip;

internal interface IDesktopPeer
{
    DesktopState State { get; }
    T Call<T>(string operation, object? value = null);
    Task<T> CallAsync<T>(string operation, object? value = null);
}
internal sealed record HistoryCommand(string Operation, string[]? Ids = null, bool Value = false, long Revision = 0);
internal sealed record QueueView(PasteQueueState State, PasteQueueRow[] Items);
internal sealed record UiRequest(string Operation, System.Text.Json.JsonElement Value);
internal sealed record UiReply(System.Text.Json.JsonElement Value, string? Error = null);
internal sealed record UiNavigation(long Sequence, string Page, string? Message = null, bool FromNotice = false);
internal sealed record UiPresence(long Sequence, long Hwnd, bool Visible, bool Busy, bool SettingsOpen = false);
internal sealed record PairView(int Seconds, string? Code, string? Name, bool Pending, bool Confirmed,
    bool Outgoing = false, bool OutgoingConfirmed = false);
internal sealed record LanView(bool Enabled, int Port, bool ReceiveRealtime, string Status, string? Problem,
    bool ConnectionErrors, string? ConnectionProblem, bool ContentErrors, string[] Connected,
    WindowsDnsSd.Found[] Found, PairView Pair);
internal sealed record DavView(SyncChannel Channel, string Profile, string Endpoint, string Directory, string User,
    bool Automatic, bool Running, string Status, string LastSuccess);
internal sealed record TransferView(string LocalId, FileTransferInfo[] Rows, BatchStatus[] Batches,
    string Directory, Dictionary<string,string> Labels, Dictionary<string,bool> Legacy,
    Dictionary<string,bool> Waiting, Dictionary<string,string?> Sources, Dictionary<string,string?> Saved,
    Dictionary<string,string> Capabilities);
internal sealed record DesktopState(int Protocol, int ParentId, string DataDirectory, long Revision, AppSettings Settings,
    bool QueueCollecting, bool QueueOperation, bool Pasting, bool Quitting, long Target, string? Status,
    string? TrayInvite, UiNavigation Navigation, LanView? Lan, DavView? Dav, TransferView? Transfers);
internal sealed record TransferDecision(string Id, string Action, string? Directory);
internal sealed record OfferFile(string Path, string Peer);
internal sealed record OfferBatch(BatchScan Scan, string Peer, string? RetryOf);
internal sealed record DavConfiguration(string Endpoint, string Directory, string User, string Password);
internal sealed record OcrResult(HistoryItem Item, string Text);
internal sealed record SettingWrite(string Key, string Value);
