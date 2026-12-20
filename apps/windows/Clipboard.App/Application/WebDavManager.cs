using Clip.Lan;

namespace Clip;

internal sealed partial class WebDavManager : IAsyncDisposable
{
    private readonly HistoryService service;
    private readonly LanManager lan;
    private readonly IDavCredentials secrets;
    private readonly Func<string,string,string,WebDavTransport> factory;
    private readonly object gate=new();
    private CancellationTokenSource? runToken, timerToken;
    private Task? run;
    private volatile bool suspended;
    internal SyncCoordinator Coordinator { get; }
    private string status="WebDAV · 手动同步";
    internal string Status { get => remote?.State.Dav?.Status ?? status; private set => status=value; }
    internal event Action? Changed;
    internal bool Running { get { if(remote is not null) return remote.State.Dav!.Running; lock(gate) return run is { IsCompleted:false }; } }
    internal string Profile=>remote is not null ? remote.State.Dav!.Profile : service.Repository.GetSetting("dav.profile")??"";
    internal string Root=>service.Repository.GetSetting("dav.root")??"";
    internal string Endpoint=>remote is not null ? remote.State.Dav!.Endpoint : service.Repository.GetSetting("dav.endpoint")??"https://dav.jianguoyun.com/dav/";
    internal string Directory=>remote is not null ? remote.State.Dav!.Directory : service.Repository.GetSetting("dav.directory")??"clipboard/v1/";
    internal string User=>remote is not null ? remote.State.Dav!.User : service.Repository.GetSetting("dav.user")??"";
    internal bool Automatic=>remote is not null ? remote.State.Dav!.Automatic : service.Repository.GetSetting("dav.auto")=="true";
    internal string Diagnostics()=>Protocol.Encode(new { channel=Coordinator.Channel.ToString(),configured=Profile!="",automatic=Automatic,running=Running,deviceValidation="pending" });
    internal string LastSuccess=>remote is not null ? remote.State.Dav!.LastSuccess : Profile==""?"尚未同步":long.TryParse(service.Repository.DavGet(Profile,"last-success"),out var value)?DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("MM-dd HH:mm:ss"):"尚未同步";
    internal WebDavManager(HistoryService service,LanManager lan,IDavCredentials? credentials=null,Func<string,string,string,WebDavTransport>? transportFactory=null)
    {
        this.service=service; this.lan=lan;
        secrets=credentials??new WindowsCredentialStore(); factory=transportFactory??((root,user,password)=>new WebDavTransport(root,user,password));
        var selected=Enum.TryParse<SyncChannel>(service.Repository.GetSetting("sync.channel"),out var saved)?saved:service.Repository.GetSetting("lan.running")=="true"?SyncChannel.Lan:SyncChannel.Off;
        Coordinator=new(async old=> { if(old==SyncChannel.Lan) await lan.DisableDirect(); if(old==SyncChannel.WebDav) await Stop(); },
            async next=> { if(next==SyncChannel.Lan) await lan.EnableDirect(); },
            channel=> { service.Repository.SetSetting("sync.channel",channel.ToString()); if(channel==SyncChannel.WebDav)suspended=false; Schedule(); Changed?.Invoke(); },selected);
        lan.SelectLanRequested=()=>Coordinator.Select(SyncChannel.Lan); lan.SelectOffRequested=()=>Coordinator.Select(SyncChannel.Off);
        Schedule();
    }
    private static Uri ServiceEndpoint(string endpoint) => new(endpoint.Trim().TrimEnd('/')+"/");
    internal static string ComposeRoot(string endpoint,string directory)
    {
        var uri=ServiceEndpoint(endpoint);
        if(uri.Scheme!="https" || uri.UserInfo!="" || uri.Query!="" || uri.Fragment!="") throw new InvalidDataException("HTTPS required");
        var parts=directory.Trim('/').Split('/'); if(parts.Any(p=>string.IsNullOrWhiteSpace(p) || p is "." or ".." || p.Contains('\\'))) throw new InvalidDataException();
        return new Uri(uri,string.Join('/',parts.Select(Uri.EscapeDataString))+"/").AbsoluteUri;
    }
    private (string User,string Password) Credentials(string root,string user,string password)
    {
        if(string.IsNullOrWhiteSpace(user) || user.Contains(':')) throw new InvalidDataException();
        var profile=Protocol.Hash(Protocol.Utf8(root+"\n"+user));
        return password!=""?(user,password):secrets.Load(profile)??throw new InvalidOperationException("请输入应用密码");
    }
    internal async Task Configure(string endpoint,string directory,string user,string password)
    {
        if(remote is not null) { await remote.CallAsync<bool>("dav.configure",new DavConfiguration(endpoint,directory,user,password)); return; }
        var root=ComposeRoot(endpoint,directory); var credentials=Credentials(root,user,password); var profile=Protocol.Hash(Protocol.Utf8(root+"\n"+user));
        await Stop(); var old=Profile; secrets.Save(profile,credentials.User,credentials.Password);
        await service.MutateAsync(r=> {
            r.EnableLan(lan.Identity.Hello.DeviceId);
            if(old!="" && old!=profile) r.DavWrite(old,new(){["export"]="false"});
            r.DavWrite(profile,new(){["export"]="true",["blocked"]="false"});
            r.SetSetting("dav.endpoint",endpoint.Trim()); r.SetSetting("dav.directory",directory); r.SetSetting("dav.root",root); r.SetSetting("dav.user",user); r.SetSetting("dav.profile",profile);
        });
        if(old!="" && old!=profile) secrets.Delete(old);
        suspended=false; Status="配置已保存 · 点击立即同步"; Schedule(); Changed?.Invoke();
    }
    internal Task Probe(string endpoint,string directory,string user,string password)
    {
        if(remote is not null) return remote.CallAsync<bool>("dav.probe",new DavConfiguration(endpoint,directory,user,password));
        var root=ComposeRoot(endpoint,directory); var credentials=Credentials(root,user,password);
        var profile=Protocol.Hash(Protocol.Utf8(root+"\n"+user));
        return StartJob(async token=> {
            using var transport=Transport(endpoint,root,credentials.User,credentials.Password,probe:true);
            await transport.Probe(token);
            if(profile==Profile && secrets.Load(profile)==credentials)
                service.Repository.DavWrite(profile,new(){["blocked"]="false"});
            Status="连接测试通过 · 尚未同步历史";
        },probe:true);
    }
    private WebDavTransport Transport(string endpoint,string root,string user,string password,bool probe=false)
    {
        var profile=Protocol.Hash(Protocol.Utf8(root+"\n"+user));
        void Write(Dictionary<string,string> values)
        {
            if(probe) values.Remove("blocked");
            if(values.Count>0) service.Repository.DavWrite(profile,values);
        }
        var policy=new DavRequestGate(k=>service.Repository.DavGet(profile,k),Write,new Uri(root).Host.Equals("dav.jianguoyun.com",StringComparison.OrdinalIgnoreCase));
        var result=factory(root,user,password);
        result.Endpoint=ServiceEndpoint(endpoint);
        result.BeforeRequest=_=> { policy.Before(); return Task.CompletedTask; };
        result.Policy=policy.Execute;
        return result;
    }
    internal Task Sync(bool manual=true) => remote is not null ? remote.CallAsync<bool>("dav.sync",manual) : StartJob(async token=> {
        if(Coordinator.Channel!=SyncChannel.WebDav || Profile=="") throw new InvalidOperationException("请先保存WebDAV配置");
        var profile=Profile;
        if(!manual && service.Repository.DavGet(profile,"blocked")=="true") return;
        var credentials=secrets.Load(profile)??throw new InvalidOperationException("请重新输入应用密码");
        using var transport=Transport(Endpoint,Root,credentials.User,credentials.Password);
        var engine=new WebDavEngine(service.Repository,transport,profile,lan.Identity.Hello.DeviceId) {
            ImageLimit=Math.Min(25L*1024*1024,service.Settings.SingleImageMiB*1024L*1024),
            DownloadDirectory=Path.Combine(HistoryRepository.DataDirectory,"dav-downloads",profile),InstallImage=service.InstallLanAsync,
            Progress=text=> { Status=text; Changed?.Invoke(); }
        };
        await engine.Run(token); await service.MutateAsync(_=> { });
        service.Repository.DavWrite(profile,new(){["blocked"]="false"});
        Status=engine.Missing==0?"同步完成 · 历史已交换":$"历史已交换 · {engine.Missing} 份正文未完成，可重试";
    });
    private Task StartJob(Func<CancellationToken,Task> operation,bool probe=false)
    {
        lock(gate) {
            if(suspended) return Task.CompletedTask;
            if(run is { IsCompleted:false }) return run;
            runToken?.Dispose(); runToken=new(); var token=runToken.Token;
            run=Task.Run(async()=> {
                try { Status="正在连接 WebDAV"; Changed?.Invoke(); await operation(token); }
                catch(OperationCanceledException) { Status="同步已取消 · 已完成进度保留"; }
                catch(InvalidOperationException e) { Status=e.Message; }
                catch(DavPausedException e) { Status="限流等待至 "+DateTimeOffset.FromUnixTimeMilliseconds(e.Until).ToLocalTime().ToString("HH:mm"); }
                catch(DavException e)
                {
                    if(!probe && Profile!="" && e.Status is >=400 and <500) service.Repository.DavWrite(Profile,new(){["blocked"]="true"});
                    var reason=e.Status switch {
                        401 => "认证失败，请检查用户名和应用密码",
                        403 when e.Method=="MKCOL" => "服务器拒绝创建目录，请检查目录写入权限",
                        403 => "服务器拒绝访问，请检查目录权限",
                        404 when e.Method=="PROPFIND" => "找不到目录，请检查 WebDAV 服务地址",
                        _ => "服务器拒绝请求，请检查地址与方法支持"
                    };
                    Status=$"{reason}（{e.Method} HTTP {e.Status}）";
                }
                catch(Exception e) when(e is InvalidDataException or System.Text.Json.JsonException) { if(!probe && Profile!="")service.Repository.DavWrite(Profile,new(){["blocked"]="true"}); Status="同步库或内容校验失败，请检查远端目录；未清理本地历史"; }
                catch(Exception) { Status="同步未完成，请检查配置、网络或存储空间后重试"; }
                finally { Changed?.Invoke(); }
            }); return run;
        }
    }
    internal void Cancel() { if(remote is not null) { remote.Call<bool>("dav.cancel"); return; } lock(gate) runToken?.Cancel(); }
    internal async Task Stop()
    {
        suspended=true;
        timerToken?.Cancel(); Task? pending; lock(gate) { runToken?.Cancel(); pending=run; }
        if(pending is not null) await pending;
    }
    internal void SetAutomatic(bool value) { if(remote is not null) { remote.Call<bool>("dav.automatic",value); return; } service.Repository.SetSetting("dav.auto",value.ToString().ToLowerInvariant()); Schedule(); }
    private void Schedule()
    {
        timerToken?.Cancel();
        if(Coordinator?.Channel!=SyncChannel.WebDav || !Automatic || Profile=="") return;
        timerToken=new(); var token=timerToken.Token;
        _=Task.Run(async()=> { try { while(!token.IsCancellationRequested) { await Sync(false); await Task.Delay(TimeSpan.FromMinutes(5),token); } } catch(OperationCanceledException) { } });
    }
    public async ValueTask DisposeAsync() { await Stop(); runToken?.Dispose(); timerToken?.Dispose(); }
}
