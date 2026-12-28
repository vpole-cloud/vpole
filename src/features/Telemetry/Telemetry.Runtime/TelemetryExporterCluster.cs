// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;

namespace Pole.Features.Telemetry.Runtime;

/// <summary>An object with the name of an exporter object belongs to somebody else.</summary>
internal sealed class TelemetryExporterOwnershipException(
    string kind,
    string name
) : Exception($"The {kind} '{name}' exists and does not belong to the telemetry exporter.");

internal sealed record StoredTelemetryExporterState(
    TelemetryExporterState State,
    string? ResourceVersion
);

/// <summary>The Kubernetes objects of the exporter. It changes only objects that carry the labels of the exporter.</summary>
internal sealed class TelemetryExporterCluster(
    IKubernetes client,
    TelemetryExporterSettings settings
)
{
    private const string StateName = TelemetryExporterManifest.Name + "-state";
    private const string StateKey = "state.json";

    private static readonly JsonSerializerOptions StateJson = new() { RespectRequiredConstructorParameters = true };
    private const string AuthorityName = TelemetryExporterManifest.Name + "-authority";
    private const string PodRevisionLabel = "controller-revision-hash";

    private static readonly string Selector = string.Join(
        ',',
        TelemetryExporterManifest.Labels.Select(label => $"{label.Key}={label.Value}"));

    private string Namespace => settings.Namespace;

    /// <summary>False when vPole has never started an exporter here.</summary>
    public async Task<bool> ExistsAsync(CancellationToken ct) =>
        await ReadNamespaceAsync(ct) is { } existing && IsOwned(existing);

    public async Task EnsureNamespaceAsync(CancellationToken ct) => RequireOwned(
        await ReadNamespaceAsync(ct) ?? await client.CoreV1.CreateNamespaceAsync(
            TelemetryExporterManifest.BuildNamespace(settings),
            cancellationToken: ct));

    public async Task EnsureNetworkPolicyAsync(V1NetworkPolicy desired, CancellationToken ct)
    {
        var existing
            = await FindAsync(() => StoredNetworkPolicy.ReadAsync(client, desired.Metadata.Name, Namespace, ct));
        if (existing is null)
        {
            await client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(desired, Namespace, cancellationToken: ct);
            return;
        }

        if (existing.Matches(desired))
            return;
        var current = await client.NetworkingV1.ReadNamespacedNetworkPolicyAsync(
            desired.Metadata.Name,
            Namespace,
            cancellationToken: ct);
        RequireOwned(current);
        desired.Metadata.ResourceVersion = current.Metadata.ResourceVersion;
        await client.NetworkingV1.ReplaceNamespacedNetworkPolicyAsync(
            desired,
            desired.Metadata.Name,
            Namespace,
            cancellationToken: ct);
    }

    public async Task EnsureServiceAsync(CancellationToken ct)
    {
        if (await FindAsync(() => client.CoreV1.ReadNamespacedServiceAsync(
                TelemetryExporterManifest.Name,
                Namespace,
                cancellationToken: ct)) is { } existing)
            RequireOwned(existing);
        else
            await client.CoreV1.CreateNamespacedServiceAsync(
                TelemetryExporterManifest.BuildService(settings),
                Namespace,
                cancellationToken: ct);
    }

    public async Task<TelemetryCertificate> EnsureAuthorityAsync(DateTimeOffset now, CancellationToken ct)
    {
        var existing = await ReadSecretAsync(Namespace, AuthorityName, ct);
        if (existing is not null && ReadCertificate(existing) is { } current &&
            TelemetryCertificates.IsUsableAuthority(current, now))
            return current;
        var authority = TelemetryCertificates.CreateAuthority(now);
        await WriteSecretAsync(Namespace, AuthorityName, CertificateData(authority, null), existing, ct);
        return authority;
    }

    /// <summary>Renews the certificate in the Secret when it is due. The collector reads the file again by itself.</summary>
    /// <returns>False when the namespace does not exist, or the Secret belongs to somebody else.</returns>
    public async Task<bool> EnsureCertificateAsync(
        string namespaceName,
        string secretName,
        TelemetryCertificate authority,
        IReadOnlyCollection<string> dnsNames,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = await FindAsync(() => client.CoreV1.ReadNamespacedSecretAsync(
            secretName,
            namespaceName,
            cancellationToken: ct));
        if (existing is not null && !IsOwned(existing))
            return false;
        if (existing is not null && ReadCertificate(existing) is { } current &&
            Text(existing, "ca.crt") == authority.Certificate &&
            TelemetryCertificates.IsCurrent(current, authority, dnsNames, now))
            return true;
        var issued = dnsNames.Count > 0
            ? TelemetryCertificates.IssueServer(authority, secretName, dnsNames, now)
            : TelemetryCertificates.IssueClient(authority, secretName, now);
        try
        {
            await WriteSecretAsync(namespaceName, secretName, CertificateData(issued, authority), existing, ct);
            return true;
        }
        catch (HttpOperationException exception) when (IsStatus(exception, HttpStatusCode.NotFound))
        {
            return false;
        }
    }

    /// <summary>Whether vPole has written the certificate there.</summary>
    public async Task<bool> HasCertificateAsync(
        string namespaceName,
        string secretName,
        CancellationToken ct) => await FindAsync(() => client.CoreV1.ReadNamespacedSecretAsync(
        secretName,
        namespaceName,
        cancellationToken: ct)) is { } existing && IsOwned(existing);

    /// <summary>
    ///     A state that another version of vPole has written can lack something. The exporter then gets a new revision, and
    ///     old pods and configurations go as after a revocation: the lost state may have waited for one.
    /// </summary>
    public async Task<StoredTelemetryExporterState> ReadStateAsync(CancellationToken ct)
    {
        if (await ReadSecretAsync(Namespace, StateName, ct) is not { } secret)
            return new StoredTelemetryExporterState(TelemetryExporterState.Initial, null);
        TelemetryExporterState? state = null;
        try
        {
            state = JsonSerializer.Deserialize<TelemetryExporterState>(secret.Data[StateKey], StateJson);
        }
        catch (JsonException)
        {
            // Written again with the next revision.
        }

        return new StoredTelemetryExporterState(
            state ?? TelemetryExporterState.Initial with { Revoked = true },
            secret.Metadata.ResourceVersion);
    }

    /// <summary>Fails with a conflict when another server has written the state since it was read.</summary>
    public async Task<StoredTelemetryExporterState> WriteStateAsync(
        StoredTelemetryExporterState previous,
        TelemetryExporterState state,
        CancellationToken ct)
    {
        var secret = BuildSecret(
            Namespace,
            StateName,
            new Dictionary<string, byte[]> { [StateKey] = JsonSerializer.SerializeToUtf8Bytes(state) });
        secret.Metadata.ResourceVersion = previous.ResourceVersion;
        var written = previous.ResourceVersion is null
            ? await client.CoreV1.CreateNamespacedSecretAsync(secret, Namespace, cancellationToken: ct)
            : await client.CoreV1.ReplaceNamespacedSecretAsync(secret, StateName, Namespace, cancellationToken: ct);
        return new StoredTelemetryExporterState(state, written.Metadata.ResourceVersion);
    }

    public async Task<IReadOnlyDictionary<string, string>> ReadFilesAsync(long revision, CancellationToken ct) =>
        (await ListConfigurationAsync(ct)).Where(secret => Revision(secret) == revision)
        .SelectMany(secret => secret.Data)
        .ToDictionary(file => file.Key, file => Encoding.UTF8.GetString(file.Value), StringComparer.Ordinal);

    /// <summary>Creates what is missing. The Secrets of a revision never change.</summary>
    public async Task CreateConfigurationAsync(IEnumerable<V1Secret> secrets, CancellationToken ct)
    {
        var existing = (await ListConfigurationAsync(ct)).Select(secret => secret.Metadata.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var secret in secrets.Where(secret => !existing.Contains(secret.Metadata.Name)))
            await client.CoreV1.CreateNamespacedSecretAsync(secret, Namespace, cancellationToken: ct);
    }

    /// <summary>Deletes the configuration of all revisions before <paramref name="revision" />.</summary>
    public async Task DeleteConfigurationBeforeAsync(long revision, CancellationToken ct)
    {
        foreach (var secret in (await ListConfigurationAsync(ct)).Where(secret => Revision(secret) < revision))
            await KubernetesExtensions.DeleteIfExistsAsync(() =>
                client.CoreV1.DeleteNamespacedSecretAsync(secret.Metadata.Name, Namespace, cancellationToken: ct));
    }

    public async Task<V1StatefulSet?> ReadStatefulSetAsync(CancellationToken ct)
    {
        var existing = await FindAsync(() => client.AppsV1.ReadNamespacedStatefulSetAsync(
            TelemetryExporterManifest.Name,
            Namespace,
            cancellationToken: ct));
        if (existing is not null)
            RequireOwned(existing);
        return existing;
    }

    public async Task WriteStatefulSetAsync(
        V1StatefulSet desired,
        V1StatefulSet? existing,
        CancellationToken ct)
    {
        if (existing is null)
        {
            await client.AppsV1.CreateNamespacedStatefulSetAsync(desired, Namespace, cancellationToken: ct);
            return;
        }

        desired.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
        // Kubernetes refuses another template for the volumes.
        desired.Spec.VolumeClaimTemplates = existing.Spec.VolumeClaimTemplates;
        await client.AppsV1.ReplaceNamespacedStatefulSetAsync(
            desired,
            TelemetryExporterManifest.Name,
            Namespace,
            cancellationToken: ct);
    }

    /// <summary>The volumes stay, so data that waits is still there when the exporter starts again.</summary>
    public async Task StopPodsAsync(V1StatefulSet statefulSet, CancellationToken ct)
    {
        if (statefulSet.Spec.Replicas == 0)
            return;
        statefulSet.Spec.Replicas = 0;
        await client.AppsV1.ReplaceNamespacedStatefulSetAsync(
            statefulSet,
            TelemetryExporterManifest.Name,
            Namespace,
            cancellationToken: ct);
    }

    public async Task<IReadOnlyList<V1Pod>> ListPodsAsync(CancellationToken ct) =>
    [
        .. (await client.CoreV1.ListNamespacedPodAsync(Namespace, labelSelector: Selector, cancellationToken: ct))
        .Items,
    ];

    public async Task DeletePodsOfOtherRevisionsAsync(V1StatefulSet statefulSet, CancellationToken ct)
    {
        foreach (var pod in (await ListPodsAsync(ct)).Where(pod => !IsUpdated(pod, statefulSet)))
            await KubernetesExtensions.DeleteIfExistsAsync(() =>
                client.CoreV1.DeleteNamespacedPodAsync(pod.Metadata.Name, Namespace, cancellationToken: ct));
    }

    public static bool IsUpdated(V1Pod pod, V1StatefulSet statefulSet) =>
        pod.Metadata.Labels?.TryGetValue(PodRevisionLabel, out var revision) == true &&
        revision == statefulSet.Status?.UpdateRevision;

    private Task<V1Namespace?> ReadNamespaceAsync(CancellationToken ct) =>
        FindAsync(() => client.CoreV1.ReadNamespaceAsync(Namespace, cancellationToken: ct));

    private async Task<IList<V1Secret>> ListConfigurationAsync(CancellationToken ct) =>
        (await client.CoreV1.ListNamespacedSecretAsync(
            Namespace,
            labelSelector: $"{Selector},{TelemetryExporterManifest.RevisionKey}",
            cancellationToken: ct)).Items;

    private async Task<V1Secret?> ReadSecretAsync(
        string namespaceName,
        string name,
        CancellationToken ct)
    {
        var secret = await FindAsync(() =>
            client.CoreV1.ReadNamespacedSecretAsync(name, namespaceName, cancellationToken: ct));
        if (secret is not null)
            RequireOwned(secret);
        return secret;
    }

    private async Task WriteSecretAsync(
        string namespaceName,
        string name,
        Dictionary<string, byte[]> data,
        V1Secret? existing,
        CancellationToken ct)
    {
        var desired = BuildSecret(namespaceName, name, data);
        if (existing is null)
        {
            await client.CoreV1.CreateNamespacedSecretAsync(desired, namespaceName, cancellationToken: ct);
            return;
        }

        desired.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
        await client.CoreV1.ReplaceNamespacedSecretAsync(desired, name, namespaceName, cancellationToken: ct);
    }

    private static V1Secret BuildSecret(
        string namespaceName,
        string name,
        Dictionary<string, byte[]> data) => new()
    {
        ApiVersion = "v1",
        Kind = "Secret",
        Metadata = new V1ObjectMeta
        {
            Name = name,
            NamespaceProperty = namespaceName,
            Labels = TelemetryExporterManifest.Labels,
        },
        Type = "Opaque",
        Data = data,
    };

    private static Dictionary<string, byte[]> CertificateData(
        TelemetryCertificate certificate,
        TelemetryCertificate? authority)
    {
        var data = new Dictionary<string, byte[]>
        {
            ["tls.crt"] = Encoding.ASCII.GetBytes(certificate.Certificate),
            ["tls.key"] = Encoding.ASCII.GetBytes(certificate.PrivateKey),
        };
        if (authority is not null)
            data["ca.crt"] = Encoding.ASCII.GetBytes(authority.Certificate);
        return data;
    }

    private static TelemetryCertificate? ReadCertificate(V1Secret secret) =>
        Text(secret, "tls.crt") is { } certificate && Text(secret, "tls.key") is { } key
            ? new TelemetryCertificate(certificate, key)
            : null;

    private static string? Text(V1Secret secret, string key) => secret.Data?.TryGetValue(key, out var value) == true
        ? Encoding.UTF8.GetString(value)
        : null;

    private static long Revision(V1Secret secret) => long.Parse(
        secret.Metadata.Labels[TelemetryExporterManifest.RevisionKey],
        CultureInfo.InvariantCulture);

    private static void RequireOwned<T>(T existing)
        where T : IKubernetesObject<V1ObjectMeta>
    {
        if (!IsOwned(existing))
            throw new TelemetryExporterOwnershipException(typeof(T).Name[2..], existing.Metadata.Name);
    }

    private static bool IsOwned<T>(T existing)
        where T : IKubernetesObject<V1ObjectMeta> => existing.Metadata.Labels is { } labels &&
        TelemetryExporterManifest.Labels.All(label =>
            labels.TryGetValue(label.Key, out var value) && value == label.Value);

    private static async Task<T?> FindAsync<T>(Func<Task<T>> read)
        where T : class
    {
        try
        {
            return await read();
        }
        catch (HttpOperationException exception) when (IsStatus(exception, HttpStatusCode.NotFound))
        {
            return null;
        }
    }

    private static bool IsStatus(HttpOperationException exception, HttpStatusCode status) =>
        exception.Response?.StatusCode == status;
}
