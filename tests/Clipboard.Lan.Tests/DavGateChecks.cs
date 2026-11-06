using Clip.Lan;

internal static class DavGateChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        var state=new Dictionary<string,string>(); long now=0;
        var gate=new DavRequestGate(k=>state.GetValueOrDefault(k),values=>{foreach(var(k,v) in values)state[k]=v;},true,()=>now);
        for(var i=0;i<240;i++) gate.Before();
        try { gate.Before(); throw new Exception("quota expected"); } catch(DavPausedException e) { check(e.Until==1800000,"WebDAV durable request budget stops at 240"); }
        now=1800000; gate.Before(); check(state["requests"]=="1","WebDAV budget resumes after rolling window");
        try { await gate.Execute(()=>throw new DavException(429,TimeSpan.FromSeconds(10)),default); } catch(DavPausedException) { }
        try { gate.Before(); throw new Exception(); } catch(DavPausedException e) { check(e.Until==now+10000,"WebDAV Retry-After cooldown persists across new tasks"); }
        now+=11000;
        try { await gate.Execute(()=>throw new DavException(401),default); } catch(DavException) { check(gate.Blocked,"WebDAV authorization failure blocks periodic retries"); }
        gate.Unblock(); check(!gate.Blocked,"WebDAV saved credentials can explicitly unblock sync");
        using var cancelled=new CancellationTokenSource(); cancelled.Cancel();
        try { await gate.Execute(()=>Task.FromResult<byte[]?>([]),cancelled.Token); throw new Exception(); } catch(OperationCanceledException) { check(true,"WebDAV cancellation prevents network operation"); }
    }
}
