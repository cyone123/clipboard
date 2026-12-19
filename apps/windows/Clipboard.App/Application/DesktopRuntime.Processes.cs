using System.Text.Json;
using Clip.Lan;
using Microsoft.UI.Xaml;
namespace Clip;

internal sealed partial class DesktopRuntime
{
    private readonly UiProcessSession? uiProcess;
    private readonly DesktopPipeClient? peer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer? peerTimer;
    private bool polling;
    private bool navigationPending;
    internal void RequestUiRefresh()
    {
        if(peer is null || Quitting) return;
        navigationPending=true;
        _=PollPeerAsync();
    }
    private long navigationSequence;
    private long revision;
    private PairingClient? outgoingPair;
    private CancellationTokenSource? pairingStop;
    private string? outgoingCode;
    private bool outgoingConfirmed;
    internal bool IsUiProcess => peer is not null;
    internal int OtherProcessId => peer?.ParentId ?? uiProcess?.ProcessId ?? 0;
    internal nint RemoteHwnd => (nint)(uiProcess?.Hwnd ?? 0);
    internal bool UseUiProcess => uiProcess is not null;
    internal DesktopRuntime(DesktopPipeClient peer)
    {
        this.peer=peer;
        Host=new Native(this,uiOnly:true);
        Clipboard=new RemoteClipboard(peer);
        Service=new HistoryService(peer);
        if(peer.State.Lan is not null)
        {
            Lan=new LanManager(Service,peer);
            WebDav=new WebDavManager(Service,Lan,peer);
        }
        cleanupTimer=Dispatcher.CreateTimer();
        releaseTimer=Dispatcher.CreateTimer(); releaseTimer.IsRepeating=false;
        releaseTimer.Tick+=async(_,_)=>await ReleasePanelIfDueAsync();
        restoreTarget=Host.RestoreTarget; requestPaste=Native.RequestPasteAsync;
        peerTimer=Dispatcher.CreateTimer(); peerTimer.Interval=TimeSpan.FromMilliseconds(400);
        peerTimer.Tick+=async(_,_)=>await PollPeerAsync();
        if(App.IsSmokeTest && double.TryParse(Environment.GetEnvironmentVariable("CLIP_UI_IDLE_MS"),
            System.Globalization.CultureInfo.InvariantCulture,out var milliseconds)) HiddenLifetime=TimeSpan.FromMilliseconds(milliseconds);
    }
    private sealed class RemoteClipboard(IDesktopPeer peer) : IClipboardWriter
    {
        public void WriteText(string text)=>peer.Call<bool>("clipboard.text",text);
        public void WriteFiles(IReadOnlyList<string> paths)=>throw new InvalidOperationException("文件复制应通过后台条目命令。");
        public void WriteImage(byte[] png,byte[] dib,string? path=null)=>throw new InvalidOperationException("图片复制应通过后台条目命令。");
    }
    internal async Task StartUiAsync()
    {
        var parent=System.Diagnostics.Process.GetProcessById(peer!.ParentId);
        _=WatchParentAsync(parent);
        await ApplyNavigationAsync(peer.State.Navigation);
        if(peer.State.Status is {} status) Report(status);
        peerTimer!.Start();
    }
    private async Task WatchParentAsync(System.Diagnostics.Process parent)
    {
        using(parent) await parent.WaitForExitAsync().ConfigureAwait(false);
        Dispatcher.TryEnqueue(()=>Application.Current.Exit());
    }
    private async Task PollPeerAsync()
    {
        if(polling || Quitting || releasing) return;
        polling=true;
        navigationPending=false;
        try
        {
            var previous=peer!.State;
            var state=await peer.CallAsync<DesktopState>("state",Presence());
            if(releasing || Quitting) return;
            peer.State=state;
            Service.ApplyRemoteSettings(state.Settings);
            if(state.Quitting) { _=QuitUiAsync(); return; }
            if(state.Revision!=previous.Revision) Changed?.Invoke();
            if(state.Status!=previous.Status && state.Status is {} status) Report(status);
            Lan?.Files.RemoteChanged(); WebDav?.RemoteChanged(); TransfersChanged?.Invoke();
            await ApplyNavigationAsync(state.Navigation);
        }
        catch(Exception error) when(error is IOException or TimeoutException or OperationCanceledException)
        { Diagnostics.Log("ui-disconnected",error); _=QuitUiAsync(); }
        finally
        {
            polling=false;
            if(navigationPending && !Quitting && !releasing) _=PollPeerAsync();
        }
    }
    private UiPresence Presence()=>new(navigationSequence,Window is null ? 0 : (long)Host.Hwnd,
        Window?.AppWindow.IsVisible==true, Window?.CommandsBlocked==true,Window?.SettingsOpen==true);
    private async Task ApplyNavigationAsync(UiNavigation navigation)
    {
        if(navigation.Sequence<=navigationSequence || Quitting) return;
        navigationSequence=navigation.Sequence;
        Host.SetTarget((nint)peer!.State.Target);
        if(navigation.Page=="quit") { _=QuitUiAsync(); return; }
        if(navigation.Page=="hide")
        {
            if(Window is null)
            {
                await peer!.CallAsync<bool>("ui.retire",navigationSequence);
                Quitting=true; peerTimer?.Stop(); Application.Current.Exit();
            }
            else { HidePanel(); await peer!.CallAsync<bool>("ui.presence",Presence()); }
            return;
        }
        if(navigation.Page=="toggle" && Window?.AppWindow.IsVisible==true && Host.IsPanelForeground)
        { HidePanel(); await peer!.CallAsync<bool>("ui.presence",Presence()); return; }
        ShowPanel();
        await peer!.CallAsync<bool>("ui.presence",Presence());
        await Window!.WaitForPanelReadyAsync();
        if(navigation.Sequence!=navigationSequence || Quitting) return;
        if(navigation.Page=="process-check" && App.IsSmokeTest)
        {
            var first=Service.Repository.SearchSummaries().First();
            await Service.ExecuteAsync(new("favorite",[first.Id],true));
            await Service.SaveSettingsAsync(Service.Settings with {Theme="Dark"});
            await Window.ExerciseLifecycleUiAsync();
            // The prior presence can still say a just-closed dialog is busy.
            await peer.CallAsync<DesktopState>("state",Presence() with {Busy=true});
            if(!await ExecuteQueueCommandAsync(new("queue.add",[first.Id])))
                throw new InvalidOperationException("A stale dialog presence blocked the UI queue command");
            await peer.CallAsync<DesktopState>("state",Presence());
            if(Lan!.Files.Rows.FirstOrDefault(x=>x.File.Name=="process-invitation.txt" && x.State=="pending") is {} invitation)
                await Lan.Files.Decide(invitation,"accept",Lan.Files.DefaultDirectory);
        }
        if(navigation.Page=="settings") Window.Settings_Click(this,new RoutedEventArgs());
        if(navigation.Page=="transfers") Window.OpenTransferPanel(navigation.FromNotice);
        if(navigation.Page=="queue") Window.ShowQueue();
        if(navigation.Message is not null) Report(navigation.Message);
        if(navigation.Page=="collect-confirm") _=ConfirmCollectionInUiAsync();
    }
    private async Task ConfirmCollectionInUiAsync()
    {
        bool? answer=null;
        try
        {
            var operation=Window!.ConfirmQueueCollectionAsync();
            if(App.IsSmokeTest) await Window.AcceptQueueConfirmationForCheckAsync();
            answer=await operation;
        }
        catch(Exception error) { Diagnostics.Log("queue-confirmation",error); }
        try { await peer!.CallAsync<bool>("queue.confirm",answer); }
        catch(Exception error) { Diagnostics.Log("queue-confirmation-reply",error); }
    }
    private async Task QuitUiAsync()
    {
        if(Quitting) return;
        Quitting=true; peerTimer?.Stop(); releaseTimer.Stop();
        Window?.PrepareForExit();
        while(Window?.HasPendingOperation==true || releasing) await Task.Delay(25);
        if(Window is { } panel) { await panel.DestroyAsync(); Window=null; }
        Application.Current.Exit();
    }
    internal async Task<bool> ExecuteQueueCommandAsync(HistoryCommand command, bool fromUi=false)
    {
        if(peer is not null) return await peer.CallAsync<bool>("queue.command",command);
        return await ChangeQueueAsync(repository=>HistoryService.ApplyCommand(repository,command),fromUi);
    }
    private Task<object?> DispatchUiAsync(Func<Task<object?>> action)
    {
        var completion=new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!Dispatcher.TryEnqueue(async()=> { try {completion.SetResult(await action());} catch(Exception error){completion.SetException(error);} }))
            completion.SetException(new IOException("后台已退出。"));
        return completion.Task;
    }
    internal Task<object?> HandleUiRequestAsync(UiRequest request)=>DispatchUiAsync(async()=>
    {
        if(Quitting && request.Operation is not ("state" or "ui.presence" or "ui.retire" or "queue.confirm"))
            throw new InvalidOperationException("后台正在退出。");
        T Get<T>()=>request.Value.Deserialize<T>(DesktopPipe.Json)!;
        switch(request.Operation)
        {
            case "ui.presence": uiProcess!.Presence(Get<UiPresence>()); return true;
            case "state": if(request.Value.ValueKind!=JsonValueKind.Null) uiProcess!.Presence(Get<UiPresence>()); return Snapshot();
            case "ui.retire": uiProcess!.Retire(Get<long>()); return true;
            case "queue.view":
                var view=Service.Repository.GetQueueView(); return new QueueView(view.State,view.Items.ToArray());
            case "queue.confirm": uiProcess!.Confirm(Get<bool?>()); return true;
            case "settings.save":
                var settings=Get<AppSettings>(); var old=Service.Settings;
                if(!Host.ConfigureHotkeys(settings)) throw new HotkeyConflictException();
                try { await Service.SaveSettingsAsync(settings); } catch {Host.ConfigureHotkeys(old);throw;}
                return Service.Settings;
            case "history.command": await Service.ExecuteAsync(Get<HistoryCommand>()); return true;
            case "queue.command": return await ExecuteQueueCommandAsync(Get<HistoryCommand>(),fromUi:true);
            case "queue.collect": await ToggleQueueCollectionAsync(fromUi:true); return true;
            case "queue.paste": await PasteQueueNextAsync(fromUi:true); return true;
            case "capture.toggle": ToggleCapture(); return true;
            case "paste.item": return await PasteHistoryInBackgroundAsync(Get<string>());
            case "clipboard.item":
                var item=Service.Repository.GetActive(Get<string>()) ?? throw new InvalidOperationException("记录已不存在。");
                if(item.Kind=="files") foreach(var path in item.Text!.Split('\n')) File.GetAttributes(path);
                await WriteItemAsync(item); return true;
            case "clipboard.text": Clipboard.WriteText(Get<string>()); return true;
            case "setting.write":
                var setting=Get<SettingWrite>();
                if(setting.Key!="bounds") throw new InvalidOperationException("不允许的界面设置操作。");
                Service.Repository.SetSetting(setting.Key,setting.Value); return true;
            case "ocr.save":
                var result=Get<OcrResult>(); var saved=false;
                await Service.MutateAsync(repository=>saved=repository.SaveImageOcrText(result.Item,result.Text)); return saved;
            case "peers": return Service.Repository.Peers();
            case "sync.select":
                var channel=Get<SyncChannel>(); if(channel!=SyncChannel.Lan) CancelOutgoingPair();
                await WebDav!.Coordinator.Select(channel); return true;
            case "lan.enable": await Lan!.Enable(Get<int?>()); return true;
            case "lan.disable": CancelOutgoingPair(); await Lan!.Disable(); return true;
            case "lan.discover": Lan!.Discover(); return true;
            case "lan.realtime": Lan!.SetRealtime(Get<bool>()); return true;
            case "lan.retry": Lan!.Retry(); return true;
            case "lan.content": Lan!.RetryIncompleteSync(); return true;
            case "lan.revoke": await Lan!.Revoke(Get<string>()); return true;
            case "pair.open": Lan!.Endpoint.OpenPairing(); return true;
            case "pair.cancel": CancelOutgoingPair(); Lan!.Endpoint.CancelPairing(); return true;
            case "pair.start": await StartOutgoingPairAsync(Get<string>()); return true;
            case "pair.confirm": await ConfirmOutgoingPairAsync(); return true;
            case "dav.configure":
                var config=Get<DavConfiguration>(); await WebDav!.Configure(config.Endpoint,config.Directory,config.User,config.Password); return true;
            case "dav.probe":
                var probe=Get<DavConfiguration>(); await WebDav!.Probe(probe.Endpoint,probe.Directory,probe.User,probe.Password); return true;
            case "dav.sync": ObserveBackground(WebDav!.Sync(Get<bool>())); return true;
            case "dav.cancel": WebDav!.Cancel(); return true;
            case "dav.automatic": WebDav!.SetAutomatic(Get<bool>()); return true;
            case "files.directory": Lan!.Files.DefaultDirectory=Get<string>(); return true;
            case "files.offer":
                var offer=Get<OfferFile>(); var files=Lan!.Files;
                var source=files.OpenSource(offer.Path);
                try { files.Offer(offer.Path,source,files.Peers.Single(x=>x.Hello.DeviceId==offer.Peer)); }
                catch { source.Dispose(); throw; } return true;
            case "files.decide":
                var decision=Get<TransferDecision>();
                var operation=Lan!.Files.Decide(Lan.Files.Rows.Single(x=>x.File.Id==decision.Id),decision.Action,decision.Directory);
                if(operation.IsCompleted) await operation; else ObserveBackground(operation); return true;
            case "batch.offer":
                var batch=Get<OfferBatch>(); return Lan!.Files.Batch.Offer(batch.Scan,Lan.Files.Peers.Single(x=>x.Hello.DeviceId==batch.Peer),batch.RetryOf);
            case "batch.retry": return Lan!.Files.Batch.RetryScan(Lan.Files.Batch.Rows.Single(x=>x.Task.Id==Get<string>()));
            case "batch.items": return Lan!.Files.Batch.Items(Get<string>());
            case "batch.details": return Lan!.Files.Batch.Details(Get<string>());
            case "batch.speed": return Lan!.Files.Batch.Speed(Get<string>());
            case "batch.load": await Lan!.Files.Batch.Load(Lan.Files.Batch.Rows.Single(x=>x.Task.Id==Get<string>())); return true;
            case "batch.decide":
                var action=Get<TransferDecision>();
                var transfer=Lan!.Files.Batch.Decide(Lan.Files.Batch.Rows.Single(x=>x.Task.Id==action.Id),action.Action,action.Directory);
                if(transfer.IsCompleted) await transfer; else ObserveBackground(transfer); return true;
            default: throw new InvalidDataException("未知的界面命令。");
        }
    });
    internal Task<bool> PasteHistoryAsync(string id) => peer is not null
        ? peer.CallAsync<bool>("paste.item",id) : PasteHistoryInBackgroundAsync(id);
    private async Task<bool> PasteHistoryInBackgroundAsync(string id)
    {
        if(Quitting || Pasting || QueueOperation) return false;
        Pasting=true;
        try
        {
            var item=Service.Repository.GetActive(id) ?? throw new InvalidOperationException("记录已不存在。");
            if(item.Kind=="files") foreach(var path in item.Text!.Split('\n')) File.GetAttributes(path);
            await WriteItemAsync(item);
            if(!restoreTarget()) { Feedback("内容已复制；无法恢复目标窗口，请手动 Ctrl+V 粘贴。"); return false; }
            await Task.Delay(80);
            if(Quitting || !await requestPaste(Host.Target)) {Feedback("内容已复制；未能请求粘贴，请手动 Ctrl+V。");return false;}
            return true;
        }
        catch(Exception error) {Diagnostics.Log("history-paste",error);Feedback("写入剪贴板失败，请稍后重试。");return false;}
        finally {Pasting=false;}
    }
    private async void ObserveBackground(Task operation)
    { try { await operation; } catch(Exception error) {Diagnostics.Log("background-operation",error);Report("后台操作未完成，请在设置或传输中检查状态。");} }
    private DesktopState Snapshot()
    {
        LanView? network=null; DavView? cloud=null; TransferView? transfers=null;
        if(Lan is not null && WebDav is not null)
        {
            var peers=Service.Repository.Peers(); var files=Lan.Files;
            var pair=Lan.Pair;
            if(outgoingPair is not null) pair=pair with { Code=outgoingCode,Name=outgoingPair.Server?.Name,Pending=true,
                Confirmed=outgoingConfirmed,Outgoing=true,OutgoingConfirmed=outgoingConfirmed };
            network=new(Lan.Enabled,Lan.Port,Lan.ReceiveRealtime,Lan.Status,Lan.Problem,Lan.HasConnectionErrors,Lan.ConnectionProblem,
                Lan.HasContentErrors,peers.Where(x=>Lan.IsConnected(x.Hello.DeviceId)).Select(x=>x.Hello.DeviceId).ToArray(),Lan.Found,pair);
            cloud=new(WebDav.Coordinator.Channel,WebDav.Profile,WebDav.Endpoint,WebDav.Directory,WebDav.User,WebDav.Automatic,
                WebDav.Running,WebDav.Status,WebDav.LastSuccess);
            var rows=files.Rows;
            transfers=new(files.LocalId,rows,files.Batch.Rows,files.DefaultDirectory,
                peers.ToDictionary(x=>x.Hello.DeviceId,files.PeerLabel),peers.ToDictionary(x=>x.Hello.DeviceId,files.Legacy),
                rows.ToDictionary(x=>x.File.Id,files.WaitingForPeer),rows.ToDictionary(x=>x.File.Id,x=>files.Source(x.File.Id)),
                rows.ToDictionary(x=>x.File.Id,x=>files.Saved(x.File.Id)),peers.ToDictionary(x=>x.Hello.DeviceId,files.Batch.Capability));
        }
        return new(1,Environment.ProcessId,HistoryRepository.DataDirectory,revision,Service.Settings,Service.QueueCollecting,
            QueueOperation,Pasting,Quitting,(long)Host.Target,Status,TrayInvite,uiProcess!.Navigation,network,cloud,transfers);
    }
    private void CancelOutgoingPair()
    { pairingStop?.Cancel(); pairingStop?.Dispose(); pairingStop=null; outgoingPair?.Dispose(); outgoingPair=null; outgoingCode=null; outgoingConfirmed=false; }
    private async Task StartOutgoingPairAsync(string address)
    {
        CancelOutgoingPair(); Lan!.Endpoint.CancelPairing();
        var candidate=new PairingClient(Lan.Identity,address); outgoingPair=candidate;
        pairingStop=new CancellationTokenSource(TimeSpan.FromSeconds(120));
        pairingStop.Token.Register(()=>Dispatcher.TryEnqueue(()=>
        { if(ReferenceEquals(outgoingPair,candidate)) CancelOutgoingPair(); }));
        try { await candidate.Start(pairingStop.Token); if(ReferenceEquals(outgoingPair,candidate)) outgoingCode=candidate.Code; }
        catch {if(ReferenceEquals(outgoingPair,candidate)) CancelOutgoingPair();throw;}
    }
    private async Task ConfirmOutgoingPairAsync()
    {
        if(outgoingPair is not { } candidate) {Lan!.Endpoint.ConfirmPairing(Lan.Endpoint.PairCode!);return;}
        outgoingConfirmed=true; var token=pairingStop!.Token;
        try
        {
            var completed=await candidate.Confirm(token);
            while(!completed && !token.IsCancellationRequested) {await Task.Delay(1000,token);completed=await candidate.Status(token);}
            if(completed && !token.IsCancellationRequested && ReferenceEquals(outgoingPair,candidate))
            {Service.Repository.SavePeer(new(candidate.Server!,candidate.Address));CancelOutgoingPair();Lan!.Retry();}
        }
        catch {if(ReferenceEquals(outgoingPair,candidate)) CancelOutgoingPair();throw;}
    }
}
