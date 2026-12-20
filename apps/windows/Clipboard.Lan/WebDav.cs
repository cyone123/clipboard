using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Clip.Lan;

public sealed record DavRecord([property:System.Text.Json.Serialization.JsonRequired] Change Event, [property:System.Text.Json.Serialization.JsonRequired] bool PayloadAvailable);
public sealed record DavBatch([property:System.Text.Json.Serialization.JsonRequired] int ProtocolVersion, [property:System.Text.Json.Serialization.JsonRequired] string RepositoryId, [property:System.Text.Json.Serialization.JsonRequired] string WriterId, [property:System.Text.Json.Serialization.JsonRequired] long Seq, [property:System.Text.Json.Serialization.JsonRequired] List<DavRecord> Records)
{
    public void Validate()
    {
        Protocol.Require(ProtocolVersion == 1 && Protocol.ValidId(RepositoryId) && Protocol.ValidId(WriterId) && Seq is > 0 and <= 9007199254740991 && Records is { Count: >0 and <=64 });
        Protocol.Require(Records!.All(r=>r?.Event is not null));
        foreach (var record in Records) record.Event.Validate();
        Protocol.Require(Protocol.Utf8(Protocol.Encode(this)).Length <= 262144);
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Path => $"streams/{WriterId}/batches/{(Seq - 1) / 256}/{Seq}.json";
}
public sealed record DavLibrary([property:System.Text.Json.Serialization.JsonRequired] int ProtocolVersion, [property:System.Text.Json.Serialization.JsonRequired] string RepositoryId);
public sealed record DavHead([property:System.Text.Json.Serialization.JsonRequired] int ProtocolVersion, [property:System.Text.Json.Serialization.JsonRequired] string RepositoryId, [property:System.Text.Json.Serialization.JsonRequired] string WriterId, [property:System.Text.Json.Serialization.JsonRequired] long Seq);
public sealed class DavException(int status, TimeSpan? retry = null, string? method = null) : IOException($"WebDAV HTTP {status}")
{ public string? Method { get; } = method; public int Status { get; } = status; public TimeSpan? Retry { get; } = retry; }

public sealed class WebDavTransport : IDisposable
{
    private readonly HttpClient http;
    public Uri Root { get; }
    public Uri Endpoint { get; set; }
    public Func<CancellationToken, Task>? BeforeRequest { get; set; }
    public Func<Func<Task<byte[]?>>,CancellationToken,Task<byte[]?>>? Policy { get; set; }
    public int LastStatus { get; private set; }
    public string? LastRange { get; private set; }
    public WebDavTransport(string root, string user, string password, HttpMessageHandler? handler = null)
    {
        Root = new Uri(root.TrimEnd('/') + "/");
        Endpoint = Root;
        Protocol.Require(Root.Scheme == "https" && Root.UserInfo == "" && Root.Query == "" && Root.Fragment == "");
        http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));
    }
    public Uri Resolve(string path)
    {
        Protocol.Require(!path.Contains('\\') && !path.Split('/').Any(p => p is "." or "..") && !path.Contains('%') && !path.Contains(':') && !path.StartsWith('/'));
        var uri = new Uri(Root, path); Protocol.Require(Root.IsBaseOf(uri)); return uri;
    }
    public async Task<byte[]?> Request(string method, string path, byte[]? data = null, Dictionary<string, string>? headers = null, int limit = 262144, CancellationToken token = default)
        => await Send(method, Resolve(path), data, headers, limit, token);
    private Task<byte[]?> Send(string method, Uri uri, byte[]? data, Dictionary<string, string>? headers, int limit, CancellationToken token)
        => Policy is null ? SendOnce(method,uri,data,headers,limit,token) : Policy(()=>SendOnce(method,uri,data,headers,limit,token),token);
    private async Task<byte[]?> SendOnce(string method, Uri uri, byte[]? data, Dictionary<string, string>? headers, int limit, CancellationToken token)
    {
        if (BeforeRequest is not null) await BeforeRequest(token);
        using var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (data is not null) request.Content = new ByteArrayContent(data);
        if (headers is not null) foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        LastStatus=(int)response.StatusCode; LastRange=response.Content.Headers.ContentRange?.ToString();
        if (response.StatusCode == HttpStatusCode.NotFound && method == "GET") return null;
        if (!response.IsSuccessStatusCode) throw new DavException((int)response.StatusCode, response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow), method);
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("WebDAV response too large");
        using var output = new MemoryStream(); await using var stream = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[65536]; int read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0) { Protocol.Require(output.Length + read <= limit); output.Write(buffer, 0, read); }
        return output.ToArray();
    }
    private readonly HashSet<string> collections = [];
    public async Task InitializeRoot(CancellationToken token)
    {
        Protocol.Require(Endpoint.IsBaseOf(Root) && Endpoint.Authority == Root.Authority && Endpoint.Scheme == Root.Scheme);
        await InspectResource(Endpoint, token);
        var current = Endpoint;
        foreach (var segment in Endpoint.MakeRelativeUri(Root).ToString().Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = new Uri(current, segment + "/");
            await EnsureDirectory(current, token);
        }
    }
    private Task<byte[]?> InspectResource(Uri uri, CancellationToken token) =>
        Send("PROPFIND", uri, null, new() { ["Depth"] = "0" }, 1048576, token);
    private async Task EnsureDirectory(Uri uri, CancellationToken token)
    {
        try { await InspectResource(uri, token); }
        catch (DavException e) when (e.Status == 404)
        {
            try { await Send("MKCOL", uri, null, null, 262144, token); }
            // Another device may have created the directory after PROPFIND.
            catch (DavException conflict) when (conflict.Status == 405) { await InspectResource(uri, token); }
        }
    }
    public async Task Ensure(string directory, CancellationToken token)
    {
        var path = "";
        foreach (var part in directory.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path += part + "/";
            if (collections.Contains(path)) continue;
            await EnsureDirectory(Resolve(path), token);
            collections.Add(path);
        }
    }
    public async Task Publish(string path, byte[] bytes, bool replace, CancellationToken token, byte[]? previous = null)
    {
        var existing = replace ? null : await Request("GET", path, limit: bytes.Length + 1, token: token);
        if (existing is not null) { Protocol.Require(existing.AsSpan().SequenceEqual(bytes)); return; }
        await Ensure(path[..path.LastIndexOf('/')], token);
        var temp = path + "." + Protocol.Id() + ".tmp";
        try
        {
            await Request("PUT", temp, bytes, token: token);
            var check = await Request("GET", temp, limit: bytes.Length + 1, token: token); Protocol.Require(check is not null && check.AsSpan().SequenceEqual(bytes));
            try { await Request("MOVE", temp, headers: new() { ["Destination"] = Resolve(path).AbsoluteUri, ["Overwrite"] = replace ? "T" : "F" }, token: token); }
            catch (DavException e) when (replace && e.Status == 409 && previous is not null)
            {
                await ReplaceExisting(path, previous, bytes, token);
            }
            catch (DavException e) when (!replace && e.Status is 412 or 409)
            { check = await Request("GET", path, limit: bytes.Length + 1, token: token); Protocol.Require(check is not null && check.AsSpan().SequenceEqual(bytes)); }
            check = await Request("GET", path, limit: bytes.Length + 1, token: token); Protocol.Require(check is not null && check.AsSpan().SequenceEqual(bytes));
        }
        finally { if (!token.IsCancellationRequested) try { await Request("DELETE", temp, token: token); } catch (DavException e) when (e.Status == 404) { } }
    }
    // Jianguoyun rejects MOVE over an existing file and exposes the entity tag only via PROPFIND.
    private async Task ReplaceExisting(string path, byte[] previous, byte[] bytes, CancellationToken token)
    {
        var body = await InspectResource(Resolve(path), token);
        using var reader = XmlReader.Create(new MemoryStream(body!), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var doc = XDocument.Load(reader);
        XNamespace dav = "DAV:";
        var tag = doc.Descendants(dav + "getetag").FirstOrDefault()?.Value.Trim();
        var current = await Request("GET", path, limit: Math.Max(previous.Length, bytes.Length), token: token);
        if (current is not null && current.AsSpan().SequenceEqual(bytes)) return;
        Protocol.Require(current is not null && current.AsSpan().SequenceEqual(previous));
        // Preserve the provider's unquoted tag. Never allow a wildcard or a list of tags.
        if (string.IsNullOrEmpty(tag) || tag.IndexOfAny(['*', ',', '\r', '\n']) >= 0 || tag.StartsWith("W/"))
            throw new DavException(409, method: "MOVE");
        await Request("PUT", path, bytes, new() { ["If-Match"] = tag }, token: token);
    }
    public async Task<string[]> Writers(CancellationToken token)
    {
        var body = await Request("PROPFIND", "streams/", headers: new() { ["Depth"] = "1" }, limit: 1048576, token: token);
        using var reader = XmlReader.Create(new MemoryStream(body!), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1048576 });
        XDocument doc; try { doc=XDocument.Load(reader); } catch(XmlException error) { throw new InvalidDataException("Invalid WebDAV XML",error); } XNamespace dav = "DAV:";
        var result = new List<string>(); var parent = Resolve("streams/");
        foreach (var row in doc.Descendants(dav + "response"))
        {
            var href = row.Element(dav + "href")?.Value ?? throw new InvalidDataException(); var uri = new Uri(Root, href);
            Protocol.Require(uri.Scheme == Root.Scheme && uri.Authority == Root.Authority && Root.IsBaseOf(uri));
            if (uri.AbsolutePath.TrimEnd('/') == parent.AbsolutePath.TrimEnd('/')) continue;
            Protocol.Require(parent.IsBaseOf(uri)); var id = Uri.UnescapeDataString(parent.MakeRelativeUri(uri).ToString()).TrimEnd('/');
            var good=row.Elements(dav+"propstat").Where(p=>p.Element(dav+"status")?.Value.Contains(" 200 ")==true);
            Protocol.Require(Protocol.ValidId(id) && good.Any(p=>p.Descendants(dav+"collection").Any()));
            result.Add(id); Protocol.Require(result.Count <= 256);
        }
        return result.Distinct().ToArray();
    }
    public async Task Probe(CancellationToken token)
    {
        await InitializeRoot(token); await Ensure(".probe", token); var path = ".probe/" + Protocol.Id();
        var initial = Protocol.Utf8("Clip WebDAV probe");
        await Publish(path, initial, false, token);
        try { await Publish(path, Protocol.Utf8("Clip WebDAV updated probe"), true, token, initial); }
        finally { if (!token.IsCancellationRequested) await Request("DELETE", path, token: token); }
    }
    public void Dispose() => http.Dispose();
}
