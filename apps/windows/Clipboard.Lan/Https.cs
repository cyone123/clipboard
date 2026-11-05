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
    private readonly WebApplication app;
    public Uri Address => new(app.Urls.Single());
    private LanHttpsHost(WebApplication app) => this.app = app;
    public static async Task<LanHttpsHost> Start(DeviceIdentity identity,
        Func<string, string, CancellationToken, Task<string>> dispatch, int port = Protocol.Port, bool loopback = false)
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
        app.MapPost("/v1/{action}", async (HttpContext context, string action) =>
        {
            if (!LocalAddress(context.Connection.RemoteIpAddress)) { context.Response.StatusCode = 403; return; }
            try
            {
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
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 };
        handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
        {
            if (cert is null || DateTime.UtcNow < cert.NotBefore.ToUniversalTime() || DateTime.UtcNow >= cert.NotAfter.ToUniversalTime()) return false;
            using var key = cert.GetECDsaPublicKey(); if (key is null || key.KeySize != 256) return false;
            var presented = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            lock (gate) { if (CandidateKey is not null && CandidateKey != presented) return false; CandidateKey = presented; return true; }
        };
        http = new(handler) { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(40) };
    }
    public async Task<string> Call(string action, string body, CancellationToken token = default)
    {
        Protocol.Require(action.Length is > 0 and < 40 && action.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
        using var response = await http.PostAsync("v1/" + action, new StringContent(body, System.Text.Encoding.UTF8, "application/json"), token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > Protocol.BodyLimit * 2) throw new InvalidDataException();
        using var stream = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream(); var buffer = new byte[16384];
        while (true) { var n = await stream.ReadAsync(buffer, token); if (n == 0) break; if (output.Length + n > Protocol.BodyLimit * 2) throw new InvalidDataException(); output.Write(buffer, 0, n); }
        return new System.Text.UTF8Encoding(false, true).GetString(output.ToArray());
    }
    public void Dispose() => http.Dispose();
}
