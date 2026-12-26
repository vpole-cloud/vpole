// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>PEM text of a certificate and its private key.</summary>
internal sealed record TelemetryCertificate(
    string Certificate,
    string PrivateKey
)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Certificate = [redacted], PrivateKey = [redacted]");
        return true;
    }
}

/// <summary>The certificates between the parts of the collector. The exporter accepts data only from their holders.</summary>
internal static class TelemetryCertificates
{
    private const string ServerPurpose = "1.3.6.1.5.5.7.3.1";
    private const string ClientPurpose = "1.3.6.1.5.5.7.3.2";

    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(90);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);
    private static readonly TimeSpan ClockDifference = TimeSpan.FromHours(1);

    public static TelemetryCertificate CreateAuthority(DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=vPole telemetry", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(now - ClockDifference, now.AddYears(10));
        return new TelemetryCertificate(certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>A certificate of an authority must outlive everything that it signs.</summary>
    public static bool IsUsableAuthority(TelemetryCertificate authority, DateTimeOffset now)
    {
        using var certificate = Read(authority);
        return certificate is not null && Expires(certificate) > now + Lifetime;
    }

    public static TelemetryCertificate IssueServer(
        TelemetryCertificate authority,
        string name,
        IReadOnlyCollection<string> dnsNames,
        DateTimeOffset now) => Issue(authority, name, ServerPurpose, dnsNames, now);

    public static TelemetryCertificate IssueClient(
        TelemetryCertificate authority,
        string name,
        DateTimeOffset now) => Issue(authority, name, ClientPurpose, [], now);

    /// <summary>Whether the authority has signed the certificate, and it is not due for renewal.</summary>
    /// <param name="certificate">The certificate to check.</param>
    /// <param name="authority">The current authority.</param>
    /// <param name="dnsNames">Names that a server certificate must have.</param>
    /// <param name="now">The current time.</param>
    public static bool IsCurrent(
        TelemetryCertificate certificate,
        TelemetryCertificate authority,
        IReadOnlyCollection<string> dnsNames,
        DateTimeOffset now)
    {
        using var issued = Read(certificate);
        using var issuer = Read(authority);
        if (issued is null || issuer is null || Expires(issued) <= now + RenewBefore || dnsNames.Any(name =>
                !issued.MatchesHostname(name, allowWildcards: false, allowCommonName: false)))
            return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(issuer);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        return chain.Build(issued);
    }

    private static TelemetryCertificate Issue(
        TelemetryCertificate authority,
        string name,
        string purpose,
        IReadOnlyCollection<string> dnsNames,
        DateTimeOffset now)
    {
        using var issuer = X509Certificate2.CreateFromPem(authority.Certificate, authority.PrivateKey);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(purpose)], true));
        if (dnsNames.Count > 0)
        {
            var names = new SubjectAlternativeNameBuilder();
            foreach (var dnsName in dnsNames)
                names.AddDnsName(dnsName);
            request.CertificateExtensions.Add(names.Build());
        }

        using var certificate = request.Create(
            issuer,
            now - ClockDifference,
            now + Lifetime,
            RandomNumberGenerator.GetBytes(16));
        return new TelemetryCertificate(certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    private static X509Certificate2? Read(TelemetryCertificate certificate)
    {
        try
        {
            return X509Certificate2.CreateFromPem(certificate.Certificate, certificate.PrivateKey);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static DateTimeOffset Expires(X509Certificate2 certificate) => certificate.NotAfter.ToUniversalTime();
}
