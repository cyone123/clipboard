namespace Clip.Lan;

public sealed class DavPausedException(long until) : IOException("WebDAV paused until " + until)
{ public long Until { get; }=until; }
public sealed class DavRequestGate(Func<string,string?> get, Action<Dictionary<string,string>> write,bool limited,Func<long>? clock=null)
{
    private long Now => (clock ?? (()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))();
    public bool Blocked => get("blocked")=="true";
    public void Unblock()=>write(new(){["blocked"]="false"});
    public void Before()
    {
        var now=Now; var until=long.Parse(get("cooldown")??"0"); if(until>now) throw new DavPausedException(until);
        if(!limited) return;
        var start=long.Parse(get("window")??"0"); var count=int.Parse(get("requests")??"0");
        if(now-start>=1800000 || now<start) { start=now; count=0; }
        if(count>=240) throw new DavPausedException(start+1800000);
        write(new(){["window"]=start.ToString(),["requests"]=(count+1).ToString()});
    }
    public async Task<byte[]?> Execute(Func<Task<byte[]?>> operation,CancellationToken token)
    {
        for(var attempt=0;;attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await operation(); }
            catch(DavException error) when(error.Status is 401 or 403) { write(new(){["blocked"]="true"}); throw; }
            catch(DavException error) when(error.Status is 429 or 503)
            { var until=Now+(long)Math.Max(1000,(error.Retry??TimeSpan.FromMinutes(30)).TotalMilliseconds); write(new(){["cooldown"]=until.ToString()}); throw new DavPausedException(until); }
            catch(HttpRequestException error) when(error.InnerException is System.Security.Authentication.AuthenticationException)
            { write(new(){["blocked"]="true"}); throw; }
            catch(Exception error) when(attempt<4 && (error is HttpRequestException or IOException && error is not DavPausedException && (error is not DavException dav || dav.Status==408 || dav.Status>=500)))
            { await Task.Delay(RetrySchedule.Delay(attempt+1,Random.Shared.NextDouble()),token); }
        }
    }
}
