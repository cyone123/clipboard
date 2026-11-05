using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Clip.Lan;

public sealed class DeviceIdentity : IDisposable
{
    public PeerHello Hello { get; private set; }
    public void SetListenPort(int port) { Protocol.Require(port is >= 1024 and <= 65535); Hello = Hello with { ListenPort = port }; }
    public ECDsa Key { get; }
    public X509Certificate2 Certificate { get; }
    public DeviceIdentity(string id, string name, ECDsa key)
    {
        Key = key; Hello = new(1, id, name, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())); Hello.Validate();
        var request = new CertificateRequest("CN=Clip LAN", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new System.Security.Cryptography.OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        // Windows TLS requires a certificate backed by a persisted key, not an ephemeral CNG handle.
        Certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static DeviceIdentity LoadWindows(string directory, string? existingId = null)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "lan-identity.dpapi");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = existingId ?? Protocol.Id();
        if (File.Exists(path))
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try { var data = Protocol.Decode<string[]>(System.Text.Encoding.UTF8.GetString(plain)); id = data[0]; key.ImportPkcs8PrivateKey(Convert.FromBase64String(data[1]), out _); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        else
        {
            var plain = Protocol.Utf8(Protocol.Encode(new[] { id, Convert.ToBase64String(key.ExportPkcs8PrivateKey()) }));
            try { var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); File.WriteAllBytes(path + ".tmp", encrypted); File.Move(path + ".tmp", path); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        return new(id, Environment.MachineName.Length > 80 ? Environment.MachineName[..80] : Environment.MachineName, key);
    }
    public string Sign(byte[] bytes) { lock (Key) return Convert.ToBase64String(Key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)); }
    public static bool Verify(string publicKey, byte[] bytes, string signature)
    {
        try { using var key = ECDsa.Create(); key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _); return key.VerifyData(bytes, Convert.FromBase64String(signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return false; }
    }
    public void Dispose() { Certificate.Dispose(); Key.Dispose(); }
}
