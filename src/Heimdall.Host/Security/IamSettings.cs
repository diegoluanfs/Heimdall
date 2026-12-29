using System.Security.Cryptography.X509Certificates;
using Npgsql;

namespace Heimdall.Host.Security;

public sealed class IamSettings
{
    public string Issuer { get; set; } = "";
    public bool RegistrationEnabled { get; set; }
    public bool AllowDevelopmentKeys { get; set; }
    public int AccessMinutes { get; set; } = 10;
    public int RefreshDays { get; set; } = 30;
    public int AbsoluteSessionDays { get; set; } = 90;
    public string? SigningPfx { get; set; }
    public string? EncryptionPfx { get; set; }
    public string? ProtectionPfx { get; set; }
    public string? CertificatePassword { get; set; }
    public string[] TrustedProxies { get; set; } = [];
    public string[] TrustedNetworks { get; set; } = [];

    public Uri Validate(bool development, string connection)
    {
        if (!Uri.TryCreate(Issuer, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("Iam:Issuer must be an absolute HTTPS origin ending in /.");
        if (AccessMinutes is < 1 or > 15 || RefreshDays is < 1 or > 30 ||
            AbsoluteSessionDays < RefreshDays || AbsoluteSessionDays > 90)
            throw new InvalidOperationException("Invalid IAM token lifetime.");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("ConnectionStrings:Iam is required.");
        var cs = new NpgsqlConnectionStringBuilder(connection);
        if (!development && cs.SslMode != SslMode.VerifyFull)
            throw new InvalidOperationException("Remote PostgreSQL requires SSL Mode=VerifyFull.");
        if (!development && (AllowDevelopmentKeys || string.IsNullOrWhiteSpace(SigningPfx) ||
            string.IsNullOrWhiteSpace(EncryptionPfx) || string.IsNullOrWhiteSpace(ProtectionPfx) ||
            string.IsNullOrWhiteSpace(CertificatePassword)))
            throw new InvalidOperationException("Persistent signing, encryption and data protection certificates required.");
        return uri;
    }

    public X509Certificate2 LoadCertificate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Certificate missing.");
        var cert = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(value), CertificatePassword,
            X509KeyStorageFlags.EphemeralKeySet);
        if (!cert.HasPrivateKey || cert.NotBefore.ToUniversalTime() > DateTime.UtcNow ||
            cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow || cert.GetRSAPublicKey()?.KeySize is not >= 2048)
            throw new InvalidOperationException("A valid RSA certificate with a private key is required.");
        return cert;
    }
}
