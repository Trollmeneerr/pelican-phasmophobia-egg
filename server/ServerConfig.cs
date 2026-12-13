using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PhasmoServer;

/// <summary>
/// Port, access key and HTTPS certificate. Key and certificate are created on first start and kept in the data folder.
/// Everything runs on one TCP port: SERVER_PORT (set by Pelican), or 16311.
/// </summary>
public sealed class ServerConfig
{
    public int Port { get; }

    public string DataDir { get; }
    public string AccessKey { get; }
    public X509Certificate2 Certificate { get; }
    public string Fingerprint => Certificate.GetCertHashString(HashAlgorithmName.SHA256);

    /// <summary>What players paste into the mod: address:port/key/fingerprint.</summary>
    public string JoinCode => $"{Text("PUBLIC_ADDRESS") ?? "<address>"}:{Port}/{AccessKey}/{Fingerprint}";

    public ServerConfig()
    {
        string port = Text("SERVER_PORT") ?? "16311";
        Port = int.TryParse(port, out int number) && number is > 0 and < 65536 ? number : throw new InvalidOperationException($"SERVER_PORT is not a port: {port}");

        DataDir = Environment.GetEnvironmentVariable("DATA_DIR") ?? "data";
        Directory.CreateDirectory(DataDir);

        string keyFile = Path.Combine(DataDir, "access-key.txt");
        if (!File.Exists(keyFile)) WritePrivate(keyFile, System.Text.Encoding.ASCII.GetBytes(Guid.NewGuid().ToString()));
        AccessKey = File.ReadAllText(keyFile).Trim();
        if (AccessKey.Length < 16) throw new InvalidOperationException($"{keyFile} must hold at least 16 characters");

        string certFile = Path.Combine(DataDir, "server.pfx");
        if (!File.Exists(certFile)) WritePrivate(certFile, CreateCertificate());
        Certificate = X509CertificateLoader.LoadPkcs12FromFile(certFile, null);
    }

    private static string? Text(string name) => Environment.GetEnvironmentVariable(name) is { } v && v.Trim() != "" ? v.Trim() : null;

    private static void WritePrivate(string path, byte[] content)
    {
        File.WriteAllBytes(path, content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static byte[] CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=phasmo-private-server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        return cert.Export(X509ContentType.Pfx);
    }
}
