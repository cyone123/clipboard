namespace Clip.Lan;

/// <summary>UI decisions depend on actual connection/pairing state, not translated status-string matching.</summary>
public sealed record LanSettingsState(bool Enabled, int TrustedPeers, int ConnectedPeers, bool ConnectionFailed,
    bool ContentFailed, int PairSeconds, bool PendingPair, bool HasCode, bool Confirmed)
{
    public string MainAction => Enabled ? "关闭 LAN" : "开启 LAN";
    public string Summary => !Enabled ? "LAN 已关闭" : TrustedPeers == 0 ? "等待添加设备" : ConnectedPeers > 0 ? $"已连接 {ConnectedPeers} / {TrustedPeers} 台设备" : "等待设备连接";
    public string Description => !Enabled ? "本机历史仍会保留；开启后自动补齐已配对设备的历史。"
        : TrustedPeers == 0 ? "允许新设备配对，再从手机连接这台电脑。"
        : ConnectedPeers > 0 ? "历史自动同步；是否更新剪贴板由每台设备自己的开关决定。"
        : "手机请打开 Clip 或开启后台同步；已配对设备上线后会自动连接。";
    public bool ShowReconnect => Enabled && TrustedPeers > 0 && ConnectionFailed;
    public bool ShowContentRetry => Enabled && TrustedPeers > 0 && ContentFailed;
    public bool ShowPairing => Enabled && PendingPair;
    public bool ShowConfirm => ShowPairing && HasCode;
    public bool CanConfirm => ShowConfirm && !Confirmed;
    public string Countdown => PairSeconds > 0 ? $"等待新设备连接 · 剩余 {PairSeconds / 60:00}:{PairSeconds % 60:00}" : "";
}
