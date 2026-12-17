using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rynda.Core;

namespace Rynda.Api.Setup;

/* Свой сертификат для сервера без домена. Срок длинный: верят не удостоверяющему центру, а отпечатку ключа из кода подключения.
   Ключ при повторном запуске остаётся прежним, поэтому подключённые устройства переживают смену адреса */
[UnsupportedOSPlatform("windows")]
public static class Certificates
{
    public const string KeyFile = "/etc/rynda/tls.key", CertFile = "/etc/rynda/tls.crt";

    public static (string Key, string Certificate) Issue(string host, string? oldKey, DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (oldKey is not null) key.ImportFromPem(oldKey);
        var request = new CertificateRequest("CN=Rynda", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip)) names.AddIpAddress(ip);
        else names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
        return (key.ExportPkcs8PrivateKeyPem() + "\n", certificate.ExportCertificatePem() + "\n");
    }

    public static string? Pin()
    {
        if (!File.Exists(CertFile)) return null;
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(CertFile);
        return ConnectCode.PinOf(certificate);
    }
}
