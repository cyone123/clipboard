using Clip.Lan;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clip;

internal sealed class SyncSettingsControl : UserControl,IDisposable
{
    private readonly WebDavManager dav;
    private readonly LanSettingsControl lanPanel;
    private readonly ComboBox channel=new(){Header="同步通道",HorizontalAlignment=HorizontalAlignment.Stretch,ItemsSource=new[]{"关闭","局域网 LAN","WebDAV"}};
    private readonly StackPanel cloud=new(){Spacing=12};
    private readonly TextBox endpoint=new(){Header="HTTPS 服务地址"},directory=new(){Header="专用同步目录"},user=new(){Header="用户名"};
    private readonly PasswordBox password=new(){Header="应用密码",PlaceholderText="留空保留当前配置的密码"};
    private readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock notice=new(){TextWrapping=TextWrapping.Wrap};
    private string? localError;
    private readonly ToggleSwitch automatic=new(){Header="每5分钟自动同步",OffContent="仅手动",OnContent="程序驻留期间同步"};
    private readonly Button sync=new(){Content="立即同步",HorizontalAlignment=HorizontalAlignment.Stretch};
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private bool refreshing,disposed,active;
    internal WeakReference LanControlReference=>new(lanPanel);
    internal void Enter() { if(active)return; active=true; timer.Tick+=Tick; dav.Changed+=OnChanged; timer.Start(); Refresh(); }
    internal void Leave() { if(!active)return; active=false; timer.Stop(); timer.Tick-=Tick; dav.Changed-=OnChanged; lanPanel.Leave(); password.Password=""; }
    private void Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender,object args)=>Refresh();
    internal SyncSettingsControl(HistoryService history,LanManager lan,WebDavManager dav,Func<ContentDialog,Task<ContentDialogResult>> showDialog)
    {
        this.dav=dav; var root=new StackPanel{Spacing=16}; root.Children.Add(channel); root.Children.Add(notice);
        lanPanel=new(history,lan,showDialog); root.Children.Add(lanPanel);
        endpoint.Text=dav.Endpoint; directory.Text=dav.Directory; user.Text=dav.User; automatic.IsOn=dav.Automatic;
        cloud.Children.Add(new TextBlock{Text="WebDAV 历史同步",FontSize=20}); cloud.Children.Add(status);
        cloud.Children.Add(new TextBlock{Text="服务端可读取内容。逻辑删除不擦除云端旧文件；本轮不自动清理云端。WebDAV不更新系统剪贴板。",TextWrapping=TextWrapping.Wrap});
        cloud.Children.Add(endpoint); cloud.Children.Add(user); cloud.Children.Add(password);
        cloud.Children.Add(new Expander{Header="高级目录设置",Content=directory,HorizontalAlignment=HorizontalAlignment.Stretch});
        var probe=new Button{Content="测试连接",HorizontalAlignment=HorizontalAlignment.Stretch};
        probe.Click+=async(_,_)=> { probe.IsEnabled=false; localError=null; try { await dav.Probe(endpoint.Text,directory.Text,user.Text,password.Password); } catch { localError="请输入有效的HTTPS地址、用户名和应用密码"; } finally { if(!disposed) {probe.IsEnabled=true;Refresh();} } }; cloud.Children.Add(probe);
        var save=new Button{Content="保存 WebDAV 配置",HorizontalAlignment=HorizontalAlignment.Stretch};
        save.Click+=async(_,_)=> {
            save.IsEnabled=false; channel.IsEnabled=false; localError=null;
            try {
                var target=WebDavManager.ComposeRoot(endpoint.Text,directory.Text); var profile=Protocol.Hash(Protocol.Utf8(target+"\n"+user.Text));
                if(history.Repository.DavGet(profile,"export")!="true") {
                    var scale=history.Repository.Statistics();
                    if(await showDialog(new ContentDialog{Title="允许向WebDAV同步历史？",Content=$"将同步当前{scale.Total:N0}条历史（收藏{scale.Favorites:N0}），图片{scale.ImageBytes/1048576d:0.#} MiB。服务端可读取正文；队列不上传。云端旧文件不会自动清理。",PrimaryButtonText="允许并保存",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close})!=ContentDialogResult.Primary || disposed) return;
                }
                await dav.Configure(endpoint.Text,directory.Text,user.Text,password.Password); password.Password="";
            } catch { localError="保存失败，请检查地址、应用密码及系统凭证存储"; } finally { if(!disposed) {save.IsEnabled=true;channel.IsEnabled=true;Refresh();} }
        }; cloud.Children.Add(save); cloud.Children.Add(sync);
        sync.Click+=async(_,_)=> { if(dav.Running) dav.Cancel(); else await dav.Sync(); Refresh(); };
        automatic.Toggled+=(_,_)=> { if(!refreshing) dav.SetAutomatic(automatic.IsOn); }; cloud.Children.Add(automatic);
        root.Children.Add(cloud); Content=root;
        channel.SelectionChanged+=async(_,_)=> {
            if(refreshing || disposed || channel.SelectedIndex<0) return; channel.IsEnabled=false; localError=null;
            try {
                var next=(SyncChannel)channel.SelectedIndex;
                if(next==SyncChannel.Lan && !history.Repository.HasLanHistoryConsent) {
                    var scale=history.Repository.Statistics();
                    if(await showDialog(new ContentDialog{Title="开启LAN并同步历史？",Content=$"当前{scale.Total:N0}条历史，图片{scale.ImageBytes/1048576d:0.#} MiB，将与可信设备同步。",PrimaryButtonText="开启",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close})!=ContentDialogResult.Primary || disposed) return;
                }
                await dav.Coordinator.Select(next);
            } catch { localError="通道切换未完成，请检查监听端口或权限"; }
            finally { if(!disposed) { channel.IsEnabled=true; Refresh(); } }
        };
        timer=DispatcherQueue.CreateTimer(); timer.Interval=TimeSpan.FromSeconds(1); Refresh();
    }
    private void OnChanged()=>DispatcherQueue.TryEnqueue(Refresh);
    private void Refresh()
    {
        if(disposed) return; refreshing=true;
        channel.SelectedIndex=(int)dav.Coordinator.Channel; automatic.IsOn=dav.Automatic;
        lanPanel.Visibility=dav.Coordinator.Channel==SyncChannel.Lan?Visibility.Visible:Visibility.Collapsed;
        if(active && dav.Coordinator.Channel==SyncChannel.Lan) lanPanel.Enter(); else lanPanel.Leave();
        cloud.Visibility=dav.Coordinator.Channel==SyncChannel.WebDav?Visibility.Visible:Visibility.Collapsed;
        status.Text=dav.Status+"\n上次成功："+dav.LastSuccess;
        notice.Text=localError??""; notice.Visibility=localError is null?Visibility.Collapsed:Visibility.Visible;
        sync.Content=dav.Running?"取消同步":"立即同步"; refreshing=false;
    }
    public void Dispose() { if(disposed)return;Leave();disposed=true;lanPanel.Dispose();Content=null; }
}
