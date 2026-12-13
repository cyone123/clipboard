using System.Net;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;

namespace Clip.Lan;

public sealed class LanHttpsHost : IAsyncDisposable
{
    public static readonly AsyncLocal<IPAddress?> RemoteAddress = new();
    private readonly WebApplication app;
    public Uri Address => new(app.Urls.Single());
    private LanHttpsHost(WebApplication app) => this.app = app;
    public static async Task<LanHttpsHost> Start(DeviceIdentity identity,
        Func<string, string, CancellationToken, Task<string>> dispatch, int port = Protocol.Port, bool loopback = false,
        FileTransfers? files = null, Func<string, SignedRequest, TrustedPeer>? authenticate = null, BatchTransfers? batches = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = typeof(LanHttpsHost).Assembly.FullName });
        builder.Logging.ClearProviders(); // Never log request bodies, URLs, identities or clipboard content.
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = Protocol.BodyLimit * 2L;
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Listen(loopback ? IPAddress.Loopback : IPAddress.Any, port, listen => listen.UseHttps(new HttpsConnectionAdapterOptions
            { ServerCertificate = identity.Certificate, SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }));
        });
        var app = builder.Build();
        if (files is not null && authenticate is not null)
            app.MapMethods("/file-transfer/v1/{action}", ["POST", "GET", "PUT"], async (HttpContext context, string action) =>
            {
                if (!LocalAddress(context.Connection.RemoteIpAddress)) { context.Response.StatusCode = 403; return; }
                try { await files.Handle(context, action, identity.Hello.DeviceId, authenticate); }
                catch (UnauthorizedAccessException) { RejectFileRequest(context, 403); }
                catch (OperationCanceledException) { context.Abort(); }
                catch (BadHttpRequestException error) { RejectFileRequest(context, error.StatusCode); }
                catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or ArgumentException or FormatException or IOException or CryptographicException)
                { RejectFileRequest(context, 400); }
            });
        if (batches is not null && authenticate is not null)
            app.MapMethods("/file-transfer/v2/{action}", ["POST", "GET", "PUT"], async (HttpContext context, string action) =>
            {
                if (!LocalAddress(context.Connection.RemoteIpAddress)) { context.Response.StatusCode = 403; return; }
                try { await batches.Handle(context, action, identity.Hello.DeviceId, authenticate); }
                catch (UnauthorizedAccessException) { RejectFileRequest(context, 403); }
                catch (OperationCanceledException) { context.Abort(); }
                catch (BadHttpRequestException e) { RejectFileRequest(context, e.StatusCode); }
                catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or ArgumentException or FormatException or IOException or CryptographicException)
                { RejectFileRequest(context, 400); }
            });
        app.MapGet("/v1/blob/{hash}", async (HttpContext context, string hash) =>
        {
            if (!LocalAddress(context.Connection.RemoteIpAddress)) { context.Response.StatusCode = 403; return; }
            try
            {
                var signed = Protocol.Decode<SignedRequest>(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(context.Request.Headers["X-Clip-Proof"].ToString())));
                var range = Protocol.Decode<PayloadRequest>(signed.Body);
                Protocol.Require(hash == range.Hash && Protocol.ValidHash(hash) && range.Offset >= 0 && range.Count is > 0 and <= Protocol.ChunkSize && context.Request.Headers.Range == $"bytes={range.Offset}-{range.Offset + range.Count - 1}");
                var result = Protocol.Decode<PayloadResult>(await dispatch("payload", Protocol.Encode(signed), context.RequestAborted));
                if (result.Data is null) { context.Response.StatusCode = 404; return; }
                var bytes = Convert.FromBase64String(result.Data); Protocol.Require(bytes.Length > 0 && bytes.Length <= range.Count);
                context.Response.StatusCode = 206; context.Response.ContentType = "application/octet-stream"; context.Response.ContentLength = bytes.Length;
                context.Response.Headers.ContentRange = $"bytes {range.Offset}-{range.Offset + bytes.Length - 1}/*"; context.Response.Headers.CacheControl = "no-store";
                await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            }
            catch (UnauthorizedAccessException) { context.Response.StatusCode = 403; }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or FormatException or ArgumentException) { context.Response.StatusCode = 400; }
        });
        app.MapPost("/v1/{action}", async (HttpContext context, string action) =>
        {
            if (!LocalAddress(context.Connection.RemoteIpAddress)) { context.Response.StatusCode = 403; return; }
            try
            {
                RemoteAddress.Value = context.Connection.RemoteIpAddress;
                using var reader = new StreamReader(context.Request.Body, new System.Text.UTF8Encoding(false, true));
                var body = await reader.ReadToEndAsync(context.RequestAborted);
                Protocol.Require(Protocol.Utf8(body).Length <= Protocol.BodyLimit * 2);
                var response = await dispatch(action, body, context.RequestAborted);
                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.WriteAsync(response, context.RequestAborted);
            }
            catch (UnauthorizedAccessException) { context.Response.StatusCode = 403; }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or CryptographicException or FormatException)
            { context.Response.StatusCode = 400; }
        });
        await app.StartAsync(); return new(app);
    }
    private static void RejectFileRequest(HttpContext context, int status)
    {
        if (context.Response.HasStarted) context.Abort();
        else context.Response.StatusCode = status;
    }

    public static bool LocalAddress(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        var b = address.GetAddressBytes();
        return b.Length == 4 ? b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 169 && b[1] == 254
            : address.IsIPv6LinkLocal || (b[0] & 0xfe) == 0xfc;
    }
    public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
}

public sealed class LanHttpsClient : IDisposable
{
    public string? CandidateKey { get; private set; }
    private readonly HttpClient http;
    public LanHttpsClient(Uri endpoint, string? publicKey, bool pairing = false)
    {
        Protocol.Require(endpoint.Scheme == "https" && endpoint.AbsolutePath == "/" && string.IsNullOrEmpty(endpoint.UserInfo) && string.IsNullOrEmpty(endpoint.Query) && string.IsNullOrEmpty(endpoint.Fragment));
        Protocol.Require(pairing || publicKey is not null);
        CandidateKey = publicKey;
        var gate = new object();
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10) };
        handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        handler.ConnectCallback = async (context, token) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
            foreach (var address in addresses.Where(LanHttpsHost.LocalAddress))
            {
                var socket = new System.Net.Sockets.Socket(address.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                try { await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token); return new System.Net.Sockets.NetworkStream(socket, true); }
                catch { socket.Dispose(); }
            }
            throw new HttpRequestException("No reachable LAN endpoint");
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        {
            var cert = certificate as X509Certificate2;
            if (cert is null || DateTime.UtcNow < cert.NotBefore.ToUniversalTime() || DateTime.UtcNow >= cert.NotAfter.ToUniversalTime()) return false;
            using var key = cert.GetECDsaPublicKey(); if (key is null || key.KeySize != 256) return false;
            var presented = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            lock (gate) { if (CandidateKey is not null && CandidateKey != presented) return false; CandidateKey = presented; return true; }
        };
        http = new(handler) { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(40) };
    }
    public Task<string> Call(string action, string body, CancellationToken token = default)
    {
        Protocol.Require(action.Length is > 0 and < 40 && action.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
        return Post("v1/" + action, body, token, action == "realtime");
    }
    internal async Task<string> Post(string path, string body, CancellationToken token, bool realtime = false)
    {
        using var realtimeTimeout = realtime ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        if (realtimeTimeout is not null) { realtimeTimeout.CancelAfter(3000); token = realtimeTimeout.Token; }
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > Protocol.BodyLimit * 2) throw new InvalidDataException();
        using var stream = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream(); var buffer = new byte[16384];
        while (true) { var n = await stream.ReadAsync(buffer, token); if (n == 0) break; if (output.Length + n > Protocol.BodyLimit * 2) throw new InvalidDataException(); output.Write(buffer, 0, n); }
        return new System.Text.UTF8Encoding(false, true).GetString(output.ToArray());
    }
    internal async Task DownloadFile(SignedRequest proof, FileInvite file, Stream destination, Action<long> progress, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "file-transfer/v1/download");
        request.Headers.Add("X-Clip-Proof", Convert.ToBase64String(Protocol.Utf8(Protocol.Encode(proof))));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
        response.EnsureSuccessStatusCode();
        Protocol.Require(response.Content.Headers.ContentLength == file.Size);
        using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
        await FileTransfers.Copy(stream, destination, file.Size, cancellation, progress);
    }
    internal async Task<(long Bytes,string Hash)> DownloadBatch(SignedRequest proof, long? size, Stream destination, Action<long> progress, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "file-transfer/v2/download");
        request.Headers.Add("X-Clip-Proof",Convert.ToBase64String(Protocol.Utf8(Protocol.Encode(proof))));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancellation.Token);
        response.EnsureSuccessStatusCode();
        Protocol.Require(size is null || response.Content.Headers.ContentLength == size);
        using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
        return await BatchTransfers.Copy(stream,destination,size,cancellation,progress);
    }
    public async Task<byte[]?> Range(PayloadRequest range, SignedRequest proof, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/blob/" + range.Hash);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(range.Offset, range.Offset + range.Count - 1);
        request.Headers.Add("X-Clip-Proof", Convert.ToBase64String(Protocol.Utf8(Protocol.Encode(proof))));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode(); Protocol.Require(response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentLength is > 0 and <= Protocol.ChunkSize);
        var bytes = await response.Content.ReadAsByteArrayAsync(token); Protocol.Require(bytes.Length <= range.Count); return bytes;
    }
    public void Dispose() => http.Dispose();
}
