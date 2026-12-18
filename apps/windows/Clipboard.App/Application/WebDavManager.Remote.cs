using Clip.Lan;
namespace Clip;
internal sealed partial class WebDavManager
{
    private readonly IDesktopPeer? remote;
    internal WebDavManager(HistoryService service, LanManager lan, IDesktopPeer remote)
    {
        this.remote=remote; this.service=service; this.lan=lan; secrets=null!; factory=null!;
        Coordinator=new(_=>Task.CompletedTask, async next=>await remote.CallAsync<bool>("sync.select",next),
            _=>{}, remote.State.Dav!.Channel);
    }
    internal SyncChannel Channel => remote?.State.Dav?.Channel ?? Coordinator.Channel;
    internal void RemoteChanged() => Changed?.Invoke();
}
