using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LibertyCore.ControlApi.Configuration;
using Microsoft.Extensions.Options;

namespace LibertyCore.ControlApi.Security;

/// <summary>
/// Provides a local 2-tier dev PKI (Root CA + CA-signed multi-SAN server cert) for Kestrel HTTPS capture termination.
/// </summary>
public sealed class LocalHttpsCertificateProvider : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly string[] RedirectedDomains =
    [
        "localhost",
        "lagavulin.ncsoft.com",
        "mobileappconfig.g.nc.com",
        "api.g.nc.com",
        "kilchoman.ncsoft.com",
        "tlcrash.gg.nc.com",
        "lime-tl-api.plaync.com",
        "lime-tl-pub.plaync.com",
        "fizz-download.playnccdn.com",
        "tl.plaync.com"
    ];

    private readonly ILogger<LocalHttpsCertificateProvider> _logger;
    private readonly X509Certificate2 _certificate;

    public LocalHttpsCertificateProvider(
        IOptions<ControlApiOptions> options,
        ILogger<LocalHttpsCertificateProvider> logger)
    {
        _logger = logger;
        _certificate = LoadOrCreateCertificate(options.Value);
    }

    public X509Certificate2 SelectCertificate(string? sniHostName)
    {
        string displaySni = string.IsNullOrWhiteSpace(sniHostName) ? "<none>" : sniHostName;
        _logger.LogInformation("[TLS] Incoming ClientHello SNI={SniHostName}", displaySni);
        return _certificate;
    }

    public void Dispose()
    {
        _certificate.Dispose();
    }

    private X509Certificate2 LoadOrCreateCertificate(ControlApiOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.HttpsCertificatePath))
        {
            string fullPath = Path.GetFullPath(options.HttpsCertificatePath);
            if (File.Exists(fullPath))
            {
                _logger.LogInformation("[TLS] Loading configured HTTPS PFX certificate from {CertPath}", fullPath);
                return X509CertificateLoader.LoadPkcs12FromFile(
                    fullPath,
                    string.IsNullOrEmpty(options.HttpsCertificatePassword) ? null : options.HttpsCertificatePassword,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
            }

            _logger.LogWarning("[TLS] Configured HttpsCertificatePath not found at {CertPath}; falling back to local 2-tier dev CA.", fullPath);
        }

        string capturesDir = ControlApiOptions.ResolveCapturesDirectory(options.CapturesDirectory);
        string certsDir = Path.Combine(capturesDir, "certs");
        Directory.CreateDirectory(certsDir);

        string rootPfxPath = Path.Combine(certsDir, "libertycore-root-ca.pfx");
        string rootCerPath = Path.Combine(certsDir, "libertycore-root-ca.cer");
        string rootPemPath = Path.Combine(certsDir, "libertycore-root-ca.pem");
        string serverPfxPath = Path.Combine(certsDir, "libertycore-server.pfx");

        using X509Certificate2 rootCa = LoadOrCreateRootCa(rootPfxPath, rootCerPath, rootPemPath);
        return LoadOrCreateLeafServerCert(rootCa, serverPfxPath, rootCerPath);
    }

    private X509Certificate2 LoadOrCreateRootCa(string rootPfxPath, string rootCerPath, string rootPemPath)
    {
        if (File.Exists(rootPfxPath))
        {
            X509Certificate2 existing = X509CertificateLoader.LoadPkcs12FromFile(
                rootPfxPath,
                password: null,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);

            if (existing.NotAfter > DateTimeOffset.UtcNow.AddDays(30))
            {
                EnsurePublicRootExports(existing, rootCerPath, rootPemPath);
                return existing;
            }

            existing.Dispose();
        }

        _logger.LogInformation("[TLS] Generating 2-tier local Root CA: {RootCerPath}", rootCerPath);

        using var rootRsa = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=LibertyCore Local Dev Root CA",
            rootRsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: true,
            hasPathLengthConstraint: true,
            pathLengthConstraint: 0,
            critical: true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            critical: true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(
            rootRequest.PublicKey,
            critical: false));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 ephemeralRoot = rootRequest.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
        byte[] rootPfxBytes = ephemeralRoot.Export(X509ContentType.Pfx);
        File.WriteAllBytes(rootPfxPath, rootPfxBytes);

        X509Certificate2 loadedRoot = X509CertificateLoader.LoadPkcs12(
            rootPfxBytes,
            password: null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);

        EnsurePublicRootExports(loadedRoot, rootCerPath, rootPemPath);
        return loadedRoot;
    }

    private static void EnsurePublicRootExports(X509Certificate2 rootCert, string rootCerPath, string rootPemPath)
    {
        if (!File.Exists(rootCerPath))
        {
            File.WriteAllBytes(rootCerPath, rootCert.Export(X509ContentType.Cert));
        }

        if (!File.Exists(rootPemPath))
        {
            File.WriteAllText(rootPemPath, rootCert.ExportCertificatePem() + Environment.NewLine, Utf8NoBom);
        }
    }

    private X509Certificate2 LoadOrCreateLeafServerCert(
        X509Certificate2 rootCa,
        string serverPfxPath,
        string rootCerPath)
    {
        if (File.Exists(serverPfxPath))
        {
            X509Certificate2 existingLeaf = X509CertificateLoader.LoadPkcs12FromFile(
                serverPfxPath,
                password: null,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);

            if (existingLeaf.NotAfter > DateTimeOffset.UtcNow.AddDays(1)
                && existingLeaf.IssuerName.RawData.SequenceEqual(rootCa.SubjectName.RawData)
                && CertificateCoversAllDomains(existingLeaf, RedirectedDomains))
            {
                _logger.LogInformation(
                    "[TLS] Loaded CA-signed multi-SAN server cert from {ServerPfxPath} (Root CA: {RootCerPath})",
                    serverPfxPath,
                    rootCerPath);
                return existingLeaf;
            }

            existingLeaf.Dispose();
        }

        _logger.LogInformation(
            "[TLS] Generating CA-signed multi-SAN server certificate for {Domains}",
            string.Join(", ", RedirectedDomains));

        using var leafRsa = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=LibertyCore Local Server",
            leafRsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")],
            critical: false));
        leafRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(
            leafRequest.PublicKey,
            critical: false));
        leafRequest.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
            rootCa,
            includeKeyIdentifier: true,
            includeIssuerAndSerial: false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        foreach (string domain in RedirectedDomains)
        {
            sanBuilder.AddDnsName(domain);
        }
        leafRequest.CertificateExtensions.Add(sanBuilder.Build());

        DateTimeOffset now = DateTimeOffset.UtcNow;
        byte[] serialNumber = RandomNumberGenerator.GetBytes(16);
        serialNumber[0] &= 0x7F;

        using X509Certificate2 signedLeaf = leafRequest.Create(
            rootCa,
            now.AddDays(-1),
            now.AddYears(1),
            serialNumber);
        using X509Certificate2 leafWithPrivateKey = signedLeaf.CopyWithPrivateKey(leafRsa);

        byte[] leafPfxBytes = leafWithPrivateKey.Export(X509ContentType.Pfx);
        File.WriteAllBytes(serverPfxPath, leafPfxBytes);

        _logger.LogInformation(
            "[TLS] Saved CA-signed server cert to {ServerPfxPath}. Trust {RootCerPath} in Windows CurrentUser\\Root so OpenSSL/libcurl and SChannel validate the chain.",
            serverPfxPath,
            rootCerPath);

        return X509CertificateLoader.LoadPkcs12(
            leafPfxBytes,
            password: null,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    private static bool CertificateCoversAllDomains(X509Certificate2 cert, string[] requiredDomains)
    {
        X509Extension? san = cert.Extensions["2.5.29.17"];
        if (san is null)
        {
            return false;
        }

        string formatted = san.Format(multiLine: false);
        foreach (string domain in requiredDomains)
        {
            if (!formatted.Contains(domain, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
