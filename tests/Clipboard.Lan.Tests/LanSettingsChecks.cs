using Clip.Lan;
using System.Security.Cryptography;

internal static class LanSettingsChecks
{
    public static void Run(Action<bool, string> check)
    {
        var off = new LanSettingsState(false, 0, 0, false, false, 0, false, false, false);
        check(off.MainAction == "开启 LAN" && !off.ShowReconnect && !off.ShowContentRetry && !off.ShowPairing, "disabled LAN offers one enable action and no stale operations");
        var empty = off with { Enabled = true, ConnectionFailed = true, ContentFailed = true };
        check(empty.MainAction == "关闭 LAN" && !empty.ShowReconnect && !empty.ShowContentRetry, "no paired devices hides both retry actions");
        var connected = empty with { TrustedPeers = 1, ConnectedPeers = 1, ConnectionFailed = false, ContentFailed = false };
        check(connected.Summary.Contains("1 / 1") && !connected.ShowReconnect && !connected.ShowContentRetry, "healthy connection has no unnecessary retry");
        check((connected with { ConnectionFailed = true }).ShowReconnect && !(connected with { ConnectionFailed = true }).ShowContentRetry, "connection failure offers reconnect independently of content retry");
        check((connected with { ContentFailed = true }).ShowContentRetry && !(connected with { ContentFailed = true }).ShowReconnect, "content failure offers sync retry independently of reconnect");
        var waiting = connected with { PairSeconds = 119 };
        check(waiting.Countdown.EndsWith("01:59") && !waiting.ShowPairing && !waiting.ShowConfirm, "pair window displays countdown without idle code controls");
        var handshake = waiting with { PendingPair = true };
        check(handshake.ShowPairing && !handshake.ShowConfirm, "actual handshake shows cancellation before code is ready");
        var ready = handshake with { HasCode = true };
        check(ready.ShowConfirm && ready.CanConfirm && !(ready with { Confirmed = true }).CanConfirm, "ready code allows one confirmation and keeps waiting state");
        check(!(ready with { PendingPair = false }).ShowPairing && !(ready with { Enabled = false }).ShowConfirm, "cancelled or disabled pairing hides controls");
        using var id = new DeviceIdentity(Protocol.Id(), "isolated", ECDsa.Create(ECCurve.NamedCurves.nistP256));
        using var store = new TestReplica(id.Hello.DeviceId);
        long clock = 0;
        var endpoint = new SyncEndpoint(id, store, time: () => clock);
        check(endpoint.PairingSecondsRemaining == 0 && !endpoint.HasPendingPair, "closed pairing window has no countdown or request");
        endpoint.OpenPairing(); check(endpoint.PairingSecondsRemaining == 120 && !endpoint.HasPendingPair, "new window starts at 120 seconds without fake request");
        clock = 1200; check(endpoint.PairingSecondsRemaining == 119, "countdown uses actual remaining monotonic time");
        clock = 120000; check(endpoint.PairingSecondsRemaining == 0 && !endpoint.HasPendingPair, "expired window stops countdown");
        endpoint.OpenPairing(); endpoint.CancelPairing(); check(endpoint.PairingSecondsRemaining == 0 && !endpoint.HasPendingPair, "cancel closes countdown immediately");
    }
}
