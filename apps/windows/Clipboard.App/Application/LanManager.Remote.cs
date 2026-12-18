namespace Clip;
internal sealed partial class LanManager
{
    private readonly IDesktopPeer? remote;
    internal LanManager(HistoryService service, IDesktopPeer remote)
    {
        this.remote=remote; this.service=service; dataDirectory=remote.State.DataDirectory;
        Identity=null!; Endpoint=null!; Files=new LanFileTransferManager(remote);
    }
    internal PairView Pair => remote?.State.Lan?.Pair ?? new(Endpoint.PairingSecondsRemaining,Endpoint.PairCode,
        Endpoint.PairName,Endpoint.HasPendingPair,Endpoint.PairConfirmedLocally);
    internal void OpenPairing() { if(remote is not null) remote.Call<bool>("pair.open"); else Endpoint.OpenPairing(); }
    internal void CancelPairing() { if(remote is not null) remote.Call<bool>("pair.cancel"); else Endpoint.CancelPairing(); }
    internal Task StartRemotePairing(string address) => remote!.CallAsync<bool>("pair.start",address);
    internal Task ConfirmRemotePairing() => remote!.CallAsync<bool>("pair.confirm");
    internal bool IsRemote => remote is not null;
}
