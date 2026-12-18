namespace Clip;
internal sealed partial class LanBatchManager
{
    private readonly IDesktopPeer? remote;
    internal LanBatchManager(IDesktopPeer remote) { this.remote=remote; identity=null!; repository=null!; }
}
