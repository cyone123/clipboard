using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Clip.Lan;

public static partial class Protocol
{
    public const int Version = 1, Port = 47381, TextLimit = 1048576, ChunkSize = 262144, BodyLimit = 2097152;
    public const long IntegerLimit = 9007199254740991;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 16, NumberHandling = JsonNumberHandling.Strict, PropertyNameCaseInsensitive = false };
    [GeneratedRegex("^[0-9a-f]{32}$")] private static partial Regex IdPattern();
    [GeneratedRegex("^[0-9a-f]{64}$")] private static partial Regex HashPattern();
    public static string Id() => Guid.NewGuid().ToString("N");
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public static byte[] Utf8(string text) => new UTF8Encoding(false, true).GetBytes(text);
    public static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool valid) { if (!valid) throw new InvalidDataException("Invalid sync protocol value"); }
    public static bool ValidId(string value) => value is not null && IdPattern().IsMatch(value);
    public static bool ValidHash(string value) => value is not null && HashPattern().IsMatch(value);
    public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Decode<T>(string value)
    {
        using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 16 });
        void Unique(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(); foreach (var property in element.EnumerateObject()) { Require(names.Add(property.Name)); Unique(property.Value); }
                if (names.Contains("kind") && names.Contains("contentId")) Require(new[] { "protocolVersion", "opId", "originDeviceId", "seq", "logicalCounter", "lifecycles", "copiedAt", "favorite", "payloadHash", "byteSize", "mime", "width", "height", "representation" }.All(names.Contains));
            }
            else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) Unique(item);
        }
        Unique(document.RootElement);
        if (typeof(T) == typeof(Change))
        {
            string[] required = ["protocolVersion", "opId", "originDeviceId", "seq", "logicalCounter", "kind", "contentId", "lifecycles", "copiedAt", "favorite", "payloadHash", "byteSize", "mime", "width", "height", "representation"];
            Require(document.RootElement.ValueKind == JsonValueKind.Object && required.All(k => document.RootElement.TryGetProperty(k, out _)));
        }
        return JsonSerializer.Deserialize<T>(value, Json) ?? throw new InvalidDataException();
    }
    // Explicit LF-separated ASCII fields, never implementation-dependent JSON canonicalization.
    public static byte[] Fields(params string[] fields)
    {
        Require(fields.All(f => !f.Contains('\n') && !f.Contains('\r')));
        return Utf8(string.Join("\n", fields));
    }
    public static string Number(long n) { Require(n >= 0 && n <= IntegerLimit); return n.ToString(CultureInfo.InvariantCulture); }
    public static byte[] RequestProof(string target, string action, string nonce, string body) => Fields("clip-request-v1", target, action, nonce, Hash(Utf8(body)));
}

public sealed record PeerHello(int ProtocolVersion, string DeviceId, string Name, string PublicKey, int ListenPort = 0)
{
    public void Validate()
    {
        Protocol.Require(ProtocolVersion == 1 && Protocol.ValidId(DeviceId) && Name.Length is > 0 and <= 80 && !Name.Any(char.IsControl) && (ListenPort == 0 || ListenPort is >= 1024 and <= 65535));
        using var key = ECDsa.Create(); key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out var read);
        Protocol.Require(read == Convert.FromBase64String(PublicKey).Length && key.KeySize == 256 && key.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7");
    }
}

public sealed record Change(int ProtocolVersion, string OpId, string OriginDeviceId, long Seq, long LogicalCounter,
    string Kind, string ContentId, string[] Lifecycles, long CopiedAt, bool Favorite = false, string? PayloadHash = null,
    long ByteSize = 0, string? Mime = null, int Width = 0, int Height = 0, string? Representation = null)
{
    public void Validate()
    {
        Protocol.Require(ProtocolVersion == 1 && Protocol.ValidId(OpId) && Protocol.ValidId(OriginDeviceId));
        Protocol.Require(ContentId is not null && Lifecycles is not null);
        Protocol.Require(Seq is > 0 and <= Protocol.IntegerLimit && LogicalCounter is > 0 and <= Protocol.IntegerLimit && CopiedAt is >= 0 and <= Protocol.IntegerLimit);
        Protocol.Require(Kind is "upsert" or "touch" or "favorite" or "delete");
        Protocol.Require(ContentId.StartsWith("text:") || ContentId.StartsWith("image:"));
        Protocol.Require(Protocol.ValidHash(ContentId[(ContentId.IndexOf(':') + 1)..]));
        Protocol.Require(Lifecycles.Length is > 0 and <= 256 && Lifecycles.All(Protocol.ValidId) && Lifecycles.Distinct().Count() == Lifecycles.Length);
        if (Kind == "upsert")
        {
            Protocol.Require(Lifecycles.Length == 1 && Protocol.ValidHash(PayloadHash!) && ContentId.EndsWith(":" + PayloadHash));
            if (ContentId.StartsWith("text:")) Protocol.Require(ByteSize is > 0 and <= Protocol.TextLimit && Mime == "text/plain" && Width == 0 && Height == 0);
            else Protocol.Require(ByteSize is > 0 and <= 104857600 && Mime is "image/png" or "image/jpeg" or "image/webp" && Width > 0 && Height > 0 && (long)Width * Height <= 40000000 && Representation is "original" or "normalized");
        }
        else Protocol.Require(PayloadHash is null && ByteSize == 0 && Mime is null && Width == 0 && Height == 0 && Representation is null);
    }
}
