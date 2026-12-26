// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using k8s.Models;

namespace Pole.Tests.Kubernetes.Telemetry;

/// <summary>The exporter as vPole will run it: no Kubernetes identity, and one set of configuration Secrets per revision.</summary>
internal static class TelemetryExporterManifests
{
    public const string Name = "vpole-telemetry-exporter";
    public const string TlsSecretName = "vpole-telemetry-exporter-tls";

    public const string Image
        = "ghcr.io/open-telemetry/opentelemetry-collector-releases/opentelemetry-collector-k8s:0.167.0" +
        "@sha256:53f16a8cca602d54c74f5f54da68911ee3a18c04a7ad3be7ef8ec5877c50fa51";

    public const int Replicas = 2;
    private const string ConfigurationDirectory = "/etc/vpole-telemetry/config";

    private static readonly Dictionary<string, string> Selector = new()
    {
        ["app.kubernetes.io/name"] = Name,
    };

    public static IEnumerable<V1Secret> Configuration(int revision, IReadOnlyDictionary<string, string> files) =>
        files.Select(file => new V1Secret
        {
            Metadata = new V1ObjectMeta { Name = SecretName(revision, file.Key) },
            Immutable = true,
            Data = new Dictionary<string, byte[]> { [file.Key] = Encoding.UTF8.GetBytes(file.Value) },
        });

    public static V1Service Service() => new()
    {
        Metadata = new V1ObjectMeta { Name = Name },
        Spec = new V1ServiceSpec
        {
            ClusterIP = "None",
            Selector = Selector,
            Ports = [new V1ServicePort { Name = "otlp-grpc", Port = 4317, TargetPort = 4317 }],
        },
    };

    public static V1StatefulSet StatefulSet(
        int revision,
        IEnumerable<string> files,
        string storageClassName) => new()
    {
        Metadata = new V1ObjectMeta { Name = Name },
        Spec = new V1StatefulSetSpec
        {
            Replicas = Replicas,
            ServiceName = Name,
            Selector = new V1LabelSelector { MatchLabels = Selector },
            Template = new V1PodTemplateSpec
            {
                Metadata = new V1ObjectMeta { Labels = Selector },
                Spec = Pod(revision, [.. files.Order(StringComparer.Ordinal)]),
            },
            VolumeClaimTemplates =
            [
                new V1PersistentVolumeClaim
                {
                    Metadata = new V1ObjectMeta { Name = "queue" },
                    Spec = new V1PersistentVolumeClaimSpec
                    {
                        AccessModes = ["ReadWriteOnce"],
                        StorageClassName = storageClassName,
                        Resources = new V1VolumeResourceRequirements
                        {
                            Requests = new Dictionary<string, ResourceQuantity> { ["storage"] = new("1Gi") },
                        },
                    },
                },
            ],
        },
    };

    private static V1PodSpec Pod(int revision, string[] files) => new()
    {
        AutomountServiceAccountToken = false,
        EnableServiceLinks = false,
        SecurityContext = RestrictedPod(10001),
        Containers =
        [
            new V1Container
            {
                Name = "collector",
                Image = Image,
                Args = [.. files.Select(file => $"--config={ConfigurationDirectory}/{file}")],
                Env =
                [
                    new V1EnvVar
                    {
                        Name = "POD_IP",
                        ValueFrom = new V1EnvVarSource
                        {
                            FieldRef = new V1ObjectFieldSelector { FieldPath = "status.podIP" },
                        },
                    },
                ],
                ReadinessProbe = new V1Probe
                {
                    HttpGet = new V1HTTPGetAction { Path = "/", Port = 13133 },
                    PeriodSeconds = 2,
                },
                SecurityContext = RestrictedContainer(),
                Resources = Resources("100m", "256Mi", "896Mi"),
                VolumeMounts =
                [
                    new V1VolumeMount { Name = "config", MountPath = ConfigurationDirectory, ReadOnlyProperty = true },
                    new V1VolumeMount { Name = "tls", MountPath = "/etc/vpole-telemetry/tls", ReadOnlyProperty = true },
                    new V1VolumeMount { Name = "queue", MountPath = "/var/lib/vpole-telemetry" },
                ],
            },
        ],
        Volumes =
        [
            new V1Volume
            {
                Name = "config",
                Projected = new V1ProjectedVolumeSource
                {
                    Sources =
                    [
                        .. files.Select(file => new V1VolumeProjection
                        {
                            Secret = new V1SecretProjection { Name = SecretName(revision, file) },
                        }),
                    ],
                },
            },
            new V1Volume { Name = "tls", Secret = new V1SecretVolumeSource { SecretName = TlsSecretName } },
        ],
    };

    public static V1PodSecurityContext RestrictedPod(long user) => new()
    {
        RunAsNonRoot = true,
        RunAsUser = user,
        RunAsGroup = user,
        FsGroup = user,
        SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" },
    };

    public static V1SecurityContext RestrictedContainer() => new()
    {
        AllowPrivilegeEscalation = false,
        ReadOnlyRootFilesystem = true,
        Capabilities = new V1Capabilities { Drop = ["ALL"] },
    };

    public static V1ResourceRequirements Resources(
        string cpu,
        string memory,
        string memoryLimit) => new()
    {
        Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new(cpu), ["memory"] = new(memory) },
        Limits = new Dictionary<string, ResourceQuantity> { ["memory"] = new(memoryLimit) },
    };

    private static string SecretName(int revision, string file) =>
        $"{Name}-r{revision}-{Path.GetFileNameWithoutExtension(file)}";
}

/// <summary>One certificate authority for the connections between the parts of the collector.</summary>
internal sealed class TelemetryCertificates : IDisposable
{
    private readonly X509Certificate2 _authority;

    public TelemetryCertificates()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=vpole-telemetry", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        _authority = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
    }

    public void Dispose() => _authority.Dispose();

    public V1Secret Issue(string secretName, string dnsName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={secretName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2") },
                false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(dnsName);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.Create(
            _authority,
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddDays(1),
            RandomNumberGenerator.GetBytes(16));
        return new V1Secret
        {
            Metadata = new V1ObjectMeta { Name = secretName },
            Type = "kubernetes.io/tls",
            Data = new Dictionary<string, byte[]>
            {
                ["tls.crt"] = Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()),
                ["tls.key"] = Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()),
                ["ca.crt"] = Encoding.ASCII.GetBytes(_authority.ExportCertificatePem()),
            },
        };
    }
}
