using Clip.Lan;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;

internal sealed class DavTestServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly Dictionary<string, byte[]?> files = new() {
        ["/"] = null, ["/dav"] = null, ["/dav/clipboard"] = null, ["/dav/clipboard/v1"] = null
    };
    public X509Certificate2 Certificate { get; }
    public string Root => app.Urls.Single() + "/dav/clipboard/v1/";
    public List<string> Requests { get; } = [];
    public List<string> Listings { get; } = [];
    public string? FailMethod; public int FailStatus = 503;
    public bool RangeEnabled = true;
    public bool RejectMoveOverwrite { get; set; }
    public bool RejectNextMatch { get; set; }
    public bool RejectEndpointCreation { get; init; }
    public string? ListingOverride;
    public string? RedirectTarget;
    public DavTestServer()
    {
        using var key = RSA.Create(2048); var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback); san.AddDnsName("localhost"); req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(5));
        Certificate = new(cert.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
        var builder = WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders(); builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(Certificate)));
        app = builder.Build(); app.Run(Handle);
    }
    public async Task Start() => await app.StartAsync();
    public HttpClientHandler Handler() => new() { AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (_, cert, _, errors) => {
        if ((errors & System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch) != 0 || cert is null) return false;
        using var chain = new X509Chain(); chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust; chain.ChainPolicy.CustomTrustStore.Add(Certificate); chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; return chain.Build(cert);
    } };
    public void Corrupt(string path, byte[]? bytes) { lock(files) { if(bytes is null) files.Remove(path); else files[path] = bytes; } }
    private async Task Handle(HttpContext c)
    {
        if(c.Request.Headers.Authorization != "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("test:secret"))) { c.Response.StatusCode=401; return; }
        var method=c.Request.Method; var path=c.Request.Path.Value!.TrimEnd('/'); if(path=="") path="/";
        using var input=new MemoryStream(); await c.Request.Body.CopyToAsync(input); byte[]? output=null;
        lock(files)
        {
            Requests.Add(method+" "+path);
            if(RejectEndpointCreation && method=="MKCOL" && path=="/dav") { c.Response.StatusCode=403; return; }
            if(FailMethod==method) { FailMethod=null; c.Response.StatusCode=FailStatus; if(RedirectTarget is not null)c.Response.Headers.Location=RedirectTarget; return; }
            var exists=files.TryGetValue(path,out var data);
            switch(method)
            {
                case "MKCOL": if(exists) c.Response.StatusCode=405; else if(!files.ContainsKey(path[..path.LastIndexOf('/')].Length==0?"/":path[..path.LastIndexOf('/')])) c.Response.StatusCode=409; else { files[path]=null; c.Response.StatusCode=201; } break;
                case "PUT":
                    if(RejectMoveOverwrite && exists && (RejectNextMatch || c.Request.Headers.IfMatch != Protocol.Hash(data!)))
                    { RejectNextMatch=false; c.Response.StatusCode=412; break; }
                    files[path]=input.ToArray(); c.Response.StatusCode=201; break;
                case "GET":
                    if(!exists || data is null) { c.Response.StatusCode=404; break; }
                    output=data;
                    if(RangeEnabled && c.Request.Headers.Range.ToString().StartsWith("bytes=")) { var parts=c.Request.Headers.Range.ToString()[6..].Split('-'); var start=int.Parse(parts[0]); var end=Math.Min(data.Length-1,int.Parse(parts[1])); output=data[start..(end+1)]; c.Response.StatusCode=206; c.Response.Headers.ContentRange=$"bytes {start}-{end}/{data.Length}"; }
                    break;
                case "DELETE": if(!files.Remove(path)) c.Response.StatusCode=404; else c.Response.StatusCode=204; break;
                case "MOVE":
                    var destination=new Uri(c.Request.Headers["Destination"].ToString()).AbsolutePath;
                    if(!exists) c.Response.StatusCode=404; else if(c.Request.Headers["Overwrite"]=="F" && files.ContainsKey(destination)) c.Response.StatusCode=412;
                    else if(RejectMoveOverwrite && files.ContainsKey(destination)) c.Response.StatusCode=409;
                    else { files[destination]=data; files.Remove(path); c.Response.StatusCode=201; } break;
                case "PROPFIND":
                    if(c.Request.Headers["Depth"]!="0") Listings.Add(path);
                    if(!exists) { c.Response.StatusCode=404; break; }
                    if(ListingOverride is not null) { output=System.Text.Encoding.UTF8.GetBytes(ListingOverride);c.Response.StatusCode=207;break; }
                    XNamespace dav="DAV:";
                    var paths=new[] {path}.Concat(c.Request.Headers["Depth"]=="1" ? files.Keys.Where(p=>p.StartsWith(path+"/") && !p[(path.Length+1)..].Contains('/')).ToArray() : []);
                    var xml=new XElement(dav+"multistatus",paths.Select(p=>new XElement(dav+"response",new XElement(dav+"href",p+(files[p] is null?"/":"")),new XElement(dav+"propstat",new XElement(dav+"prop", files[p] is byte[] bytes ? new XElement(dav+"getetag",Protocol.Hash(bytes)) : null,new XElement(dav+"resourcetype",files[p] is null?new XElement(dav+"collection"):null)),new XElement(dav+"status","HTTP/1.1 200 OK")))));
                    output=System.Text.Encoding.UTF8.GetBytes(xml.ToString()); c.Response.StatusCode=207; break;
                default: c.Response.StatusCode=405; break;
            }
        }
        if(output is not null) { c.Response.ContentLength=output.Length; await c.Response.Body.WriteAsync(output); }
    }
    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); Certificate.Dispose(); }
}
