using System.Diagnostics;
namespace Clip;

internal sealed class UiProcessSession : IAsyncDisposable
{
    private readonly DesktopRuntime runtime;
    private readonly DesktopPipeServer server;
    private Process? process;
    private int processId;
    private bool retiring;
    private bool reopen;
    private long acknowledged;
    private UiNavigation navigation = new(0,"history");
    private TaskCompletionSource<bool?>? confirmation;
    internal int ProcessId => Volatile.Read(ref processId);
    internal bool Busy { get; private set; }
    internal bool Visible { get; private set; }
    internal bool SettingsOpen { get; private set; }
    internal long Hwnd { get; private set; }
    internal UiNavigation Navigation => navigation;
    internal TimeSpan? TestIdleLifetime { get; set; }
    internal UiProcessSession(DesktopRuntime runtime)
    {
        this.runtime=runtime;
        server=new(pid=>pid==ProcessId, runtime.HandleUiRequestAsync);
    }
    internal void Open(string page="history", string? message=null, bool notice=false)
    {
        if(runtime.Quitting) return;
        if(process is {HasExited:true} dead) Exited(dead);
        navigation=new(navigation.Sequence+1,page,message,notice);
        Trace($"open {navigation.Sequence} {page} pid={ProcessId} retiring={retiring}");
        if(retiring) { reopen=true; return; }
        if(ProcessId != 0) { Native.AllowSetForegroundWindow((uint)ProcessId); Notify(); return; }
        var start=new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false,CreateNoWindow=true };
        start.ArgumentList.Add("--ui");
        if(App.IsSmokeTest) start.ArgumentList.Add("--smoke-test");
        start.Environment["CLIP_UI_PIPE"]=server.Name;
        start.Environment["CLIP_UI_PARENT"]=Environment.ProcessId.ToString();
        start.Environment["CLIP_UI_DATA"]=HistoryRepository.DataDirectory;
        if(TestIdleLifetime is { } idle) start.Environment["CLIP_UI_IDLE_MS"]=idle.TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["CLIP_UI_START_TIMESTAMP"]=Stopwatch.GetTimestamp().ToString();
        process=Process.Start(start) ?? throw new InvalidOperationException("无法启动界面进程。");
        Volatile.Write(ref processId,process.Id);
        var launched=process;
        launched.EnableRaisingEvents=true;
        launched.Exited+=(_,_)=>runtime.Dispatcher.TryEnqueue(()=>Exited(launched));
        Native.AllowSetForegroundWindow((uint)launched.Id);
    }
    private void Exited(Process exited)
    {
        if(!ReferenceEquals(process,exited)) return;
        Trace($"exited {exited.Id}");
        // An unacknowledged open request during retirement starts a fresh UI, once.
        var requested=reopen || retiring && acknowledged<navigation.Sequence;
        process=null; Volatile.Write(ref processId,0); retiring=false; reopen=false; Busy=false; Visible=false; SettingsOpen=false; Hwnd=0;
        confirmation?.TrySetResult(null); confirmation=null;
        exited.Dispose();
        if(requested && !runtime.Quitting) Open(navigation.Page,navigation.Message,navigation.FromNotice);
    }
    private void Notify()
    { if(Hwnd!=0) Native.PostMessage((nint)Hwnd,Native.UiNavigateMessage,0,0); }
    internal void Presence(UiPresence presence)
    { Trace($"presence {presence.Sequence} visible={presence.Visible} busy={presence.Busy}"); acknowledged=presence.Sequence; Hwnd=presence.Hwnd; Visible=presence.Visible; Busy=presence.Busy; SettingsOpen=presence.SettingsOpen; if(acknowledged<navigation.Sequence) Notify(); }
    internal void Retire(long sequence)
    { acknowledged=sequence; retiring=true; if(navigation.Sequence>sequence) reopen=true; }
    internal Task<bool?> ConfirmCollectionAsync()
    {
        confirmation=new(TaskCreationOptions.RunContinuationsAsynchronously);
        Open("collect-confirm");
        return confirmation.Task;
    }
    internal void Confirm(bool? value) { confirmation?.TrySetResult(value); confirmation=null; }
    private static void Trace(string text)
    {
        if(App.IsSmokeTest) File.AppendAllText(Path.Combine(AppContext.BaseDirectory,$"process-{Environment.ProcessId}.log"),$"{DateTime.UtcNow:O} {text}\n");
    }
    internal async Task StopAsync()
    {
        if(process is not { HasExited:false } child) return;
        navigation=new(navigation.Sequence+1,"quit"); Notify();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await child.WaitForExitAsync(timeout.Token); }
        catch(OperationCanceledException) { if(!child.HasExited) child.Kill(entireProcessTree:true); await child.WaitForExitAsync(); }
    }
    public async ValueTask DisposeAsync() { await StopAsync(); await server.DisposeAsync(); process?.Dispose(); }
}
