namespace Clip;
internal sealed partial class LanFileTransferManager
{
    private readonly IDesktopPeer? remote;
    internal LanFileTransferManager(IDesktopPeer remote)
    {
        this.remote=remote; identity=null!; repository=null!; discover=()=>[]; syncConnected=_=>false;
        recovered=[]; Batch=new LanBatchManager(remote);
    }
    internal void RemoteChanged() => Changed?.Invoke();
}
