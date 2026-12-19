using System.Diagnostics;
using System.Text.Json;
using Clip.Lan;
using System.Security.Cryptography;
using Microsoft.UI.Xaml;
namespace Clip;
internal sealed partial class DesktopRuntime
{
    internal async Task ParentLifetimeProbeAsync()
    {
        uiProcess!.Open();
        while(!uiProcess.Visible) await Task.Delay(50);
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory,$"parent-probe-{Environment.ProcessId}.json"),
            JsonSerializer.Serialize(new {UiProcessId=uiProcess.ProcessId}));
    }
    private async Task CheckParentLifetimeAsync()
    {
        var start=new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,CreateNoWindow=true};
        start.ArgumentList.Add("--smoke-test");start.ArgumentList.Add("--process-parent-probe");
        using var parent=Process.Start(start)!;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var path=Path.Combine(AppContext.BaseDirectory,$"parent-probe-{parent.Id}.json");
        Process? child=null;
        try
        {
            while(!File.Exists(path)) await Task.Delay(50,timeout.Token);
            using var document=JsonDocument.Parse(await File.ReadAllTextAsync(path,timeout.Token));
            child=Process.GetProcessById(document.RootElement.GetProperty("UiProcessId").GetInt32());
            parent.Kill();await parent.WaitForExitAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if(!parent.HasExited) parent.Kill(entireProcessTree:true);
            if(child is not null) {if(!child.HasExited) child.Kill();child.Dispose();}
        }
    }
    internal async Task ProcessLifecycleCheckAsync()
    {
        if(!App.IsSmokeTest || uiProcess is null) throw new InvalidOperationException("隔离进程检查不可用。");
        var samples=new List<object>();
        var runtimeIdentity=Service;
        await Service.Ready;
        await Service.SaveSettingsAsync(Service.Settings with {Paused=false,CaptureFiles=true,QueueStartBehavior="Replace",VisualEffects=false});
        await Service.MutateAsync(repository=> {for(var i=0;i<100;i++) repository.UpsertText($"Process lifetime {i:D3}",null);});
        await CheckCaptureAndQueueAsync("startup");
        await Task.Delay(3000);
        Sample("background",0);
        await Task.Delay(1500);
        var real=Environment.GetCommandLineArgs().Contains("--process-real-timeout");
        var network=Lan!;
        await network.EnableDirect();
        using var remote=new DeviceIdentity(Protocol.Id(),"Process peer",ECDsa.Create(ECCurve.NamedCurves.nistP256));
        Service.Repository.SavePeer(new(remote.Hello,null));
        using var connection=new FileTransferConnection(remote,new(network.Identity.Hello,$"https://127.0.0.1:{network.Identity.Hello.ListenPort}/"));
        using var transferTimeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var invitation=new FileInvite(Protocol.Id(),"process-invitation.txt",4);
        network.Files.DefaultDirectory=Directory.CreateDirectory(Path.Combine(HistoryRepository.DataDirectory,"received")).FullName;
        await connection.Call<FileTransferInfo>("offer",invitation,transferTimeout.Token);
        await WaitAsync(()=>TrayInvite==invitation.Id,"Background invitation was not notified");
        Require(uiProcess.ProcessId==0,"Invitation created a UI process");
        await CheckImageFilesAndRealtimeAsync();
        var children=new HashSet<int>();
        for(var cycle=1;cycle<=20;cycle++)
        {
            uiProcess.TestIdleLifetime=real && cycle==1 ? TimeSpan.FromSeconds(60) : TimeSpan.FromMilliseconds(cycle==1 ? 1500 : 250);
            var opening=Stopwatch.StartNew();
            uiProcess.Open(cycle==1 ? "process-check" : "history");
            await WaitAsync(()=>uiProcess.Visible,"UI did not become visible");
            var pid=uiProcess.ProcessId;
            if(!children.Add(pid)) throw new InvalidOperationException("UI process was reused after retirement");
            Require(Window is null && !((App)Application.Current).UiResourcesLoaded,"Background initialized XAML UI resources");
            samples.Add(new {Phase="open-latency",Cycle=cycle,Milliseconds=opening.Elapsed.TotalMilliseconds});
            Sample("ui-visible",cycle);
            if(cycle==1)
            {
                await WaitAsync(()=>network.Files.Rows.Single(x=>x.File.Id==invitation.Id).State=="accepted","UI transfer accept did not reach backend");
                // Avoid the transfer protocol's independent 60-second idle expiration.
                await connection.Call<FileTransferInfo>("cancel",invitation.Id,transferTimeout.Token);
            }
            uiProcess.Open("history");
            await Task.Delay(500);
            Require(uiProcess.ProcessId==pid,"Visible UI was duplicated");
            GatedTransferStream? source=null;
            MemoryStream? destination=null;
            Task? download=null;
            if(cycle==2)
            {
                source=new GatedTransferStream(); destination=new MemoryStream();
                var outgoing=new FileInvite(Protocol.Id(),"cross-retirement.txt",2);
                network.Files.Server.Offer(network.Files.LocalId,remote.Hello.DeviceId,outgoing,source);
                await connection.Call<FileTransferInfo>("accept",outgoing.Id,transferTimeout.Token);
                download=connection.Download(outgoing,destination,_=>{},transferTimeout.Token);
                await source.Entered.Task.WaitAsync(transferTimeout.Token);
            }
            uiProcess.Open("hide");
            await WaitAsync(()=>!uiProcess.Visible,"UI did not hide");
            if(cycle==1)
            {
                Require(uiProcess.ProcessId==pid,"UI exited before the reuse interval");
                var reopening=Stopwatch.StartNew();
                uiProcess.Open("history");
                await WaitAsync(()=>uiProcess.Visible,"Hidden UI did not reopen");
                samples.Add(new {Phase="reuse-latency",Cycle=cycle,Milliseconds=reopening.Elapsed.TotalMilliseconds});
                Require(uiProcess.ProcessId==pid,"Hidden UI was not reused");
                uiProcess.Open("hide");
                await WaitAsync(()=>!uiProcess.Visible,"Reopened UI did not hide");
                if(real) { await Task.Delay(1500); Require(uiProcess.ProcessId==pid,"Real idle timeout expired too early"); }
            }
            await WaitAsync(()=>uiProcess.ProcessId==0,"UI did not exit",real && cycle==1 ? 70000 : 15000);
            try { using var old=Process.GetProcessById(pid); Require(old.HasExited,"Old UI is still running"); }
            catch(ArgumentException) { }
            Require(ReferenceEquals(Service,runtimeIdentity) && Host.ClipboardListening,"Background service/listener was replaced");
            if(download is not null)
            {
                source!.Release.TrySetResult(); await download;
                Require(destination!.ToArray().SequenceEqual(new byte[]{1,2}),"Transfer was interrupted by UI exit");
                destination.Dispose();
            }
            await CheckCaptureAndQueueAsync("after-"+cycle);
            Sample("ui-exited",cycle);
        }
        await Service.SaveSettingsAsync(Service.Settings with {QueueStartBehavior="Ask"});
        await ToggleQueueCollectionAsync();
        Require(Service.QueueCollecting && Service.Repository.GetQueueState().Count==0,"Cross-process queue confirmation failed");
        uiProcess.Open("hide");
        await WaitAsync(()=>uiProcess.ProcessId==0,"Queue confirmation UI did not retire");
        // Abruptly terminating the owned UI must preserve the runtime and allow a new UI.
        uiProcess.Open();
        await WaitAsync(()=>uiProcess.Visible,"Crash probe UI did not start");
        using(var crashed=Process.GetProcessById(uiProcess.ProcessId)) {crashed.Kill(); await crashed.WaitForExitAsync();}
        await WaitAsync(()=>uiProcess.ProcessId==0,"Crashed UI was not reaped");
        await CheckCaptureAndQueueAsync("ui-crash");
        uiProcess.Open();
        await WaitAsync(()=>uiProcess.Visible,"UI did not recover after crash");
        uiProcess.Open("hide");
        await WaitAsync(()=>uiProcess.ProcessId==0,"Recovered UI did not retire");
        await CheckImageFilesAndRealtimeAsync();
        await CheckParentLifetimeAsync();
        await Task.Delay(5000);
        Sample("final-idle",20);
        await Task.Delay(3000);
        Require(Service.Repository.SearchSummaries().Any(x=>x.Favorite),"UI favorite command did not reach the backend");
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory,"process-lifecycle-result.json"),
            JsonSerializer.Serialize(new {Passed=true,RealTimeout=real,Children=children.Count,CrashRecovery=true,ParentExitCleanup=true,TransferAcrossUiExit=true,ImageFilesRealtime=true,QueueConfirmation=true,Samples=samples},new JsonSerializerOptions {WriteIndented=true}));
        async Task CheckCaptureAndQueueAsync(string phase)
        {
            var input=(DiagnosticClipboard)Clipboard;
            input.Publish("Process capture "+phase);
            await Service.SetQueueCollectingAsync(true,true);
            await Service.CaptureAsync();
            Require(Service.Repository.Search("Process capture "+phase).Count==1,"Background capture stopped");
            Require(Service.Repository.GetQueueState().Count==1,"Queue capture stopped");
            await PasteQueueNextAsync();
            Require(Service.Repository.GetQueueState().Cursor==1,"Background queue paste did not advance");
        }
        async Task CheckImageFilesAndRealtimeAsync()
        {
            var input=(DiagnosticClipboard)Clipboard;
            using var bitmap=new Windows.Graphics.Imaging.SoftwareBitmap(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,32,16,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
            input.Publish(null,await ImageStore.EncodeAsync(bitmap,Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId));
            await Service.CaptureAsync();
            Require(Service.Repository.Search(kind:"image").Count>0,"Background image capture stopped");
            var path=Path.Combine(HistoryRepository.DataDirectory,"process-capture.txt"); await File.WriteAllTextAsync(path,"capture");
            input.Publish(null,files:[path]); await Service.CaptureAsync();
            Require(Service.Repository.Search(kind:"files").Any(x=>x.Text==path),"Background file capture stopped");
            await Service.SaveSettingsAsync(Service.Settings with {Paused=true});
            input.Publish("paused process capture"); await Service.CaptureAsync();
            Require(Service.Repository.Search("paused process capture").Count==0,"Paused capture continued");
            await Service.SaveSettingsAsync(Service.Settings with {Paused=false});
            var item=Service.Repository.UpsertText("Process realtime write",null);
            var asset=Service.Repository.ActiveLanAsset(item.ContentId)!;
            await Task.Run(()=>network.WriteRequested!(asset,()=>true));
            Require(input.WrittenText==item.Text && Window is null,"Realtime write depended on UI");
        }
        void Sample(string phase,int cycle)
        {
            if(Environment.GetEnvironmentVariable("CLIP_PROCESS_MEASURE_DIR") is {} directory)
                File.WriteAllText(Path.Combine(directory,"phase.txt"),$"{phase}-{cycle}");
            using var process=Process.GetCurrentProcess();
            long uiPrivate=0;
            if(uiProcess.ProcessId!=0) {using var child=Process.GetProcessById(uiProcess.ProcessId);uiPrivate=child.PrivateMemorySize64;}
            samples.Add(new {TimestampUtc=DateTime.UtcNow,UiPrivateBytes=uiPrivate,TotalPrivateBytes=process.PrivateMemorySize64+uiPrivate,Phase=phase,Cycle=cycle,process.PrivateMemorySize64,process.WorkingSet64,process.HandleCount,
                ManagedBytes=GC.GetTotalMemory(false),UiProcessId=uiProcess.ProcessId});
        }
        static async Task WaitAsync(Func<bool> condition,string message,int milliseconds=20000)
        {
            using var timeout=new CancellationTokenSource(milliseconds);
            try {while(!condition()) await Task.Delay(50,timeout.Token);}
            catch(OperationCanceledException){throw new InvalidOperationException(message);}
        }
        static void Require(bool valid,string message){if(!valid)throw new InvalidOperationException(message);}
    }
}

// A real HTTPS download stays blocked in the background until its UI has exited.
internal sealed class GatedTransferStream : MemoryStream
{
    internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal GatedTransferStream():base(new byte[]{1,2}) { }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
    {
        Entered.TrySetResult(); await Release.Task.WaitAsync(token);
        return await base.ReadAsync(buffer,token);
    }
}
