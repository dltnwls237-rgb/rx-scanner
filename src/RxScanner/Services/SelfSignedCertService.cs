using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RxScanner.Services;

/// <summary>
/// Generates a local self-signed HTTPS certificate including all active LAN IPv4 addresses
/// so smartphones on the same pharmacy Wi-Fi can open the silent camera stream (getUserMedia requires HTTPS).
/// Certificate is stored in certs/ (gitignored).
/// </summary>
public sealed class SelfSignedCertService
{
    public static List<IPAddress> GetLocalLanAddresses()
    {
        var results = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(ua.Address) &&
                        !ua.Address.ToString().StartsWith("169.254."))
                    {
                        results.Add(ua.Address);
                    }
                }
            }
        }
        catch
        {
            // Fallback to loopback only if network interfaces cannot be enumerated
        }

        return results;
    }

    public static X509Certificate2 LoadOrCreateLocalCert(string certDirectory)
    {
        Directory.CreateDirectory(certDirectory);
        string pfxPath = Path.Combine(certDirectory, "rxscanner-local.pfx");
        var lanIps = GetLocalLanAddresses();

        if (File.Exists(pfxPath))
        {
            try
            {
                var existing = new X509Certificate2(pfxPath, string.Empty, X509KeyStorageFlags.Exportable);
                if (existing.NotAfter > DateTimeOffset.UtcNow.AddDays(15))
                {
                    return existing;
                }
                existing.Dispose();
            }
            catch
            {
                // Regenerate below if corrupted
            }
        }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            "CN=RxScanner Local Pharmacy Server",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        foreach (var ip in lanIps)
        {
            sanBuilder.AddIpAddress(ip);
        }

        req.CertificateExtensions.Add(sanBuilder.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false)); // Server Authentication

        using var cert = req.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(2));

        byte[] pfxBytes = cert.Export(X509ContentType.Pfx, string.Empty);
        File.WriteAllBytes(pfxPath, pfxBytes);

        return new X509Certificate2(pfxBytes, string.Empty, X509KeyStorageFlags.Exportable);
    }
}
