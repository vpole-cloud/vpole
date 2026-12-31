// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Kubernetes;

public sealed record WebServiceKubernetesApplyFailed(
    string Message
);

public sealed record WebServiceKubernetesApplied;

public sealed record WebServiceKubernetesApplyRejected(
    string FailureCode,
    string Message
);

public union WebServiceKubernetesApplyOutcome(
    WebServiceKubernetesApplied,
    WebServiceKubernetesApplyFailed,
    WebServiceKubernetesApplyRejected);

public sealed record WebServiceKubernetesDeleted;

/// <summary>Objects with our names belong to something else. They were left unchanged.</summary>
public sealed record WebServiceKubernetesOwnershipConflict(
    string Message
);

public union WebServiceKubernetesDeleteOutcome(WebServiceKubernetesDeleted, WebServiceKubernetesOwnershipConflict);

public sealed record WebServiceKubernetesCleanup(
    string Name,
    string Namespace,
    WorkloadIdentityLabels Identity
);

public static class WebServiceKubernetesResourceManager
{
    public const string OwnershipConflictCode = "KubernetesOwnershipConflict";
    public const string InvalidNameCode = "WebServiceNameInvalid";

    // cert-manager writes the TLS Secret, so it carries this name of its certificate and none of our labels.
    private const string CertificateNameAnnotation = "cert-manager.io/certificate-name";
    private const int MaximumDeleteAttempts = 3;

    public static async Task<bool> DeleteIngressForGenerationAsync(
        IKubernetes kubernetes,
        WebServiceInKubernetes webService,
        WebServiceDeploymentMetadata deployment,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task<bool>>? isCurrentGeneration = null)
    {
        var ingressName = webService.IngressName;
        V1Ingress current;
        try
        {
            current = await kubernetes.NetworkingV1.ReadNamespacedIngressAsync(
                ingressName,
                webService.Namespace,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return true;
        }

        if (!IsOwnedIngress(current, webService) || !TryGetDeploymentGeneration(current, out var currentGeneration) ||
            currentGeneration > GetDesiredGeneration(deployment))
            return false;
        if (isCurrentGeneration is not null && !await isCurrentGeneration(cancellationToken))
            return false;

        try
        {
            await kubernetes.NetworkingV1.DeleteNamespacedIngressAsync(
                ingressName,
                webService.Namespace,
                body: new V1DeleteOptions
                {
                    Preconditions = new V1Preconditions
                    {
                        Uid = current.Metadata.Uid,
                        ResourceVersion = current.Metadata.ResourceVersion,
                    },
                },
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return true;
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }

        for (var attempt = 0; attempt < 30; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var remaining = await kubernetes.NetworkingV1.ReadNamespacedIngressAsync(
                    ingressName,
                    webService.Namespace,
                    cancellationToken: cancellationToken);
                if (!IsOwnedIngress(remaining, webService) ||
                    !TryGetDeploymentGeneration(remaining, out var remainingGeneration) ||
                    remainingGeneration > GetDesiredGeneration(deployment))
                    return false;
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }

        return false;
    }

    public static async Task ApplyImagePullSecretAsync(
        IKubernetes kubernetes,
        WebServiceInKubernetes webService,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        var secret = webService.ToImagePullSecret(username, password);
        if (secret is null)
            return;

        // The web services of a namespace share this Secret, so it has no single owner to check.
        await CreateOrReplaceAsync(
            () => kubernetes.CoreV1.CreateNamespacedSecretAsync(
                secret,
                webService.Namespace,
                cancellationToken: cancellationToken),
            async () =>
            {
                var existing = await kubernetes.CoreV1.ReadNamespacedSecretAsync(
                    secret.Metadata.Name,
                    webService.Namespace,
                    cancellationToken: cancellationToken);
                secret.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
                await kubernetes.CoreV1.ReplaceNamespacedSecretAsync(
                    secret,
                    secret.Metadata.Name,
                    webService.Namespace,
                    cancellationToken: cancellationToken);
                return true;
            });
    }

    public static async Task CreateAsync(
        IKubernetes kubernetes,
        WebServiceInKubernetes webService,
        CancellationToken cancellationToken = default)
    {
        if (webService.WebService.Lifecycle is not ActiveWebServiceLifecycle)
            throw new InvalidOperationException("The WebService is not configured yet.");

        _ = webService.ToHorizontalPodAutoscaler();
        if (webService.WebService.Spec.Autoscaling is null)
            await ApplyUnversionedAutoscalerAsync(kubernetes, webService, cancellationToken);

        var configMap = webService.ToConfigMap();
        var deployment = webService.ToDeployment();
        var service = webService.ToService();
        var ingress = webService.ToIngress();

        await KubernetesExtensions.CreateIfNotExistAsync(() =>
            kubernetes.CoreV1.CreateNamespacedConfigMapAsync(
                configMap,
                webService.Namespace,
                cancellationToken: cancellationToken));

        await KubernetesExtensions.CreateIfNotExistAsync(() =>
            kubernetes.AppsV1.CreateNamespacedDeploymentAsync(
                deployment,
                webService.Namespace,
                cancellationToken: cancellationToken));

        if (webService.WebService.Spec.Autoscaling is not null)
        {
            var current = await kubernetes.AppsV1.ReadNamespacedDeploymentAsync(
                deployment.Metadata.Name,
                webService.Namespace,
                cancellationToken: cancellationToken);
            PreserveDeploymentScale(deployment, current, webService);
            await ApplyUnversionedAutoscalerAsync(kubernetes, webService, cancellationToken);
        }

        if (service is not null)
            await KubernetesExtensions.CreateIfNotExistAsync(() =>
                kubernetes.CoreV1.CreateNamespacedServiceAsync(
                    service,
                    webService.Namespace,
                    cancellationToken: cancellationToken));

        if (ingress is not null)
            await KubernetesExtensions.CreateIfNotExistAsync(() =>
                kubernetes.NetworkingV1.CreateNamespacedIngressAsync(
                    ingress,
                    webService.Namespace,
                    cancellationToken: cancellationToken));
    }

    public static async Task ReplaceAsync(
        IKubernetes kubernetes,
        WebServiceInKubernetes webService,
        CancellationToken cancellationToken = default)
    {
        if (webService.WebService.Lifecycle is not ActiveWebServiceLifecycle)
            throw new InvalidOperationException("The WebService is not configured yet.");

        _ = webService.ToHorizontalPodAutoscaler();
        if (webService.WebService.Spec.Autoscaling is null)
            await ApplyUnversionedAutoscalerAsync(kubernetes, webService, cancellationToken);

        var configMap = webService.ToConfigMap();
        var deployment = webService.ToDeployment();
        var service = webService.ToService();
        var ingress = webService.ToIngress();

        await kubernetes.CoreV1.ReplaceNamespacedConfigMapAsync(
            configMap,
            configMap.Metadata.Name,
            webService.Namespace,
            cancellationToken: cancellationToken);

        var currentDeployment = await kubernetes.AppsV1.ReadNamespacedDeploymentAsync(
            deployment.Metadata.Name,
            webService.Namespace,
            cancellationToken: cancellationToken);
        PreserveDeploymentScale(deployment, currentDeployment, webService);

        await kubernetes.AppsV1.ReplaceNamespacedDeploymentAsync(
            deployment,
            deployment.Metadata.Name,
            webService.Namespace,
            cancellationToken: cancellationToken);

        if (webService.WebService.Spec.Autoscaling is not null)
            await ApplyUnversionedAutoscalerAsync(kubernetes, webService, cancellationToken);

        if (service is null)
            await DeleteOwnedServiceAsync(
                kubernetes,
                webService.ServiceName,
                webService.Namespace,
                webService.PlacementIdentity,
                cancellationToken);
        else
            await kubernetes.CoreV1.ReplaceNamespacedServiceAsync(
                service,
                service.Metadata.Name,
                webService.Namespace,
                cancellationToken: cancellationToken);

        if (ingress is null)
            await KubernetesExtensions.DeleteIfExistsAsync(() => kubernetes.NetworkingV1.DeleteNamespacedIngressAsync(
                webService.IngressName,
                webService.Namespace,
                cancellationToken: cancellationToken));
        else
            await kubernetes.NetworkingV1.ReplaceNamespacedIngressAsync(
                ingress,
                ingress.Metadata.Name,
                webService.Namespace,
                cancellationToken: cancellationToken);
    }

    public static async Task<WebServiceKubernetesApplyOutcome> ApplyAsync(
        IKubernetes kubernetes,
        WebServiceInKubernetes webService,
        WebServiceDeploymentMetadata deploymentMetadata,
        CancellationToken cancellationToken = default,
        bool ingressAlreadyRemoved = false,
        Func<CancellationToken, Task<bool>>? isCurrentGeneration = null)
    {
        var stage = "preparing the deployment manifest";
        try
        {
            if (webService.WebService.Lifecycle is not ActiveWebServiceLifecycle)
                return new WebServiceKubernetesApplyRejected(
                    "WebServiceConfigurationPending",
                    "The WebService is not configured yet.");

            stage = "applying the autoscaling policy";
            _ = webService.ToHorizontalPodAutoscaler(deploymentMetadata);
            var autoscalerRequest = new AutoscalerApplyRequest(webService, deploymentMetadata, isCurrentGeneration);
            var preflight = await ValidateAutoscalerAsync(kubernetes, autoscalerRequest, cancellationToken);
            if (preflight is not null)
                return preflight;

            if (webService.WebService.Spec.Autoscaling is null)
            {
                var autoscalerFailure = await ApplyAutoscalerAsync(
                    kubernetes,
                    new AutoscalerApplyRequest(webService, deploymentMetadata, isCurrentGeneration),
                    cancellationToken);
                if (autoscalerFailure is not null)
                    return autoscalerFailure;
            }

            stage = "preparing the ConfigMap manifest";
            var configMap = webService.ToConfigMap();

            stage = "preparing the Deployment manifest";
            var deployment = webService.ToDeployment(deploymentMetadata);

            stage = "preparing the Service manifest";
            var service = webService.ToService();

            stage = "preparing the Ingress manifest";
            var ingress = webService.ToIngress(deploymentMetadata);

            stage = "applying the ConfigMap";
            var configMapApplied = await CreateOrReplaceAsync(
                () => kubernetes.CoreV1.CreateNamespacedConfigMapAsync(
                    configMap,
                    webService.Namespace,
                    cancellationToken: cancellationToken),
                async () =>
                {
                    var existing = await kubernetes.CoreV1.ReadNamespacedConfigMapAsync(
                        configMap.Metadata.Name,
                        webService.Namespace,
                        cancellationToken: cancellationToken);
                    if (!KubernetesWorkloadObservation.Owns(existing.Metadata, webService.PlacementIdentity))
                        return false;

                    configMap.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
                    await kubernetes.CoreV1.ReplaceNamespacedConfigMapAsync(
                        configMap,
                        configMap.Metadata.Name,
                        webService.Namespace,
                        cancellationToken: cancellationToken);
                    return true;
                });
            if (!configMapApplied)
                return ApplyConflict("ConfigMap");

            stage = "applying the Deployment";
            var deploymentApplied = await CreateOrReplaceAsync(
                () => kubernetes.AppsV1.CreateNamespacedDeploymentAsync(
                    deployment,
                    webService.Namespace,
                    cancellationToken: cancellationToken),
                async () =>
                {
                    var existing = await kubernetes.AppsV1.ReadNamespacedDeploymentAsync(
                        deployment.Metadata.Name,
                        webService.Namespace,
                        cancellationToken: cancellationToken);
                    if (!KubernetesWorkloadObservation.Owns(existing.Metadata, webService.PlacementIdentity))
                        return false;

                    PreserveDeploymentScale(deployment, existing, webService);
                    await kubernetes.AppsV1.ReplaceNamespacedDeploymentAsync(
                        deployment,
                        deployment.Metadata.Name,
                        webService.Namespace,
                        cancellationToken: cancellationToken);
                    return true;
                });
            if (!deploymentApplied)
                return ApplyConflict("Deployment");

            if (webService.WebService.Spec.Autoscaling is not null)
            {
                stage = "applying the autoscaling policy";
                var autoscalerFailure = await ApplyAutoscalerAsync(
                    kubernetes,
                    new AutoscalerApplyRequest(webService, deploymentMetadata, isCurrentGeneration),
                    cancellationToken);
                if (autoscalerFailure is not null)
                    return autoscalerFailure;
            }

            stage = "applying the Service";
            if (service is null)
            {
                // The Service of an earlier version. One of another owner stays, because this service does not need the name.
                await DeleteOwnedServiceAsync(
                    kubernetes,
                    webService.ServiceName,
                    webService.Namespace,
                    webService.PlacementIdentity,
                    cancellationToken);
            }
            else
            {
                var serviceApplied = await CreateOrReplaceAsync(
                    () => kubernetes.CoreV1.CreateNamespacedServiceAsync(
                        service,
                        webService.Namespace,
                        cancellationToken: cancellationToken),
                    async () =>
                    {
                        var existing = await kubernetes.CoreV1.ReadNamespacedServiceAsync(
                            service.Metadata.Name,
                            webService.Namespace,
                            cancellationToken: cancellationToken);
                        if (!KubernetesWorkloadObservation.Owns(existing.Metadata, webService.PlacementIdentity))
                            return false;

                        PreserveServiceOwnedFields(service, existing);
                        await kubernetes.CoreV1.ReplaceNamespacedServiceAsync(
                            service,
                            service.Metadata.Name,
                            webService.Namespace,
                            cancellationToken: cancellationToken);
                        return true;
                    });
                if (!serviceApplied)
                    return ApplyConflict("Service");
            }

            stage = "applying the Ingress";
            if (ingress is null)
            {
                if (!ingressAlreadyRemoved && !await DeleteIngressForGenerationAsync(
                        kubernetes,
                        webService,
                        deploymentMetadata,
                        cancellationToken,
                        isCurrentGeneration))
                    return new WebServiceKubernetesApplyRejected(
                        "IngressRevocationPending",
                        "The current ingress could not be confirmed revoked for this deployment generation.");
            }
            else
            {
                var ingressRejection = await ApplyIngressAsync(
                    kubernetes,
                    webService,
                    ingress,
                    deploymentMetadata,
                    cancellationToken,
                    isCurrentGeneration);
                if (ingressRejection is not null)
                    return ingressRejection;
            }

            return new WebServiceKubernetesApplied();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new WebServiceKubernetesApplyFailed(
                $"Unable to apply web service deployment in Kubernetes while {stage}.");
        }
    }

    /// <summary>Deletes every object of this web service. Objects of another owner stay and are reported afterwards.</summary>
    public static async Task<WebServiceKubernetesDeleteOutcome> DeleteAsync(
        IKubernetes kubernetes,
        WebServiceKubernetesCleanup request,
        CancellationToken cancellationToken = default)
    {
        // Kubernetes refused every object of such a service, so there is nothing to delete.
        if (!WebServiceInKubernetes.AcceptsName(request.Name))
            return new WebServiceKubernetesDeleted();

        var tlsSecretName = WebServiceInKubernetes.BuildTlsSecretName(request.Name);
        (string Kind, Func<Task<bool>> DeleteOwned)[] objects =
        [
            ("HorizontalPodAutoscaler",
                () => DeleteOwnedAsync(
                    () => ReadAutoscalerAsync(kubernetes, request, cancellationToken),
                    existing => OwnsAutoscaler(existing, request),
                    existing => DeleteAutoscalerAsync(kubernetes, existing, cancellationToken))),
            ("Ingress",
                () => DeleteOwnedAsync(
                    () => ReadIfExistsAsync(() => kubernetes.NetworkingV1.ReadNamespacedIngressAsync(
                        WebServiceInKubernetes.BuildIngressName(request.Name),
                        request.Namespace,
                        cancellationToken: cancellationToken)),
                    Owns,
                    existing => kubernetes.NetworkingV1.DeleteNamespacedIngressAsync(
                        existing.Metadata.Name,
                        request.Namespace,
                        body: OnlyIfUnchanged(existing.Metadata),
                        cancellationToken: cancellationToken))),
            ("Service",
                () => DeleteOwnedServiceAsync(
                    kubernetes,
                    WebServiceInKubernetes.BuildServiceName(request.Name),
                    request.Namespace,
                    request.Identity,
                    cancellationToken)),
            ("Deployment",
                () => DeleteOwnedAsync(
                    () => ReadIfExistsAsync(() => kubernetes.AppsV1.ReadNamespacedDeploymentAsync(
                        WebServiceInKubernetes.BuildDeploymentName(request.Name),
                        request.Namespace,
                        cancellationToken: cancellationToken)),
                    Owns,
                    existing => kubernetes.AppsV1.DeleteNamespacedDeploymentAsync(
                        existing.Metadata.Name,
                        request.Namespace,
                        body: OnlyIfUnchanged(existing.Metadata),
                        cancellationToken: cancellationToken))),
            ("ConfigMap",
                () => DeleteOwnedAsync(
                    () => ReadIfExistsAsync(() => kubernetes.CoreV1.ReadNamespacedConfigMapAsync(
                        WebServiceInKubernetes.BuildConfigMapName(request.Name),
                        request.Namespace,
                        cancellationToken: cancellationToken)),
                    Owns,
                    existing => kubernetes.CoreV1.DeleteNamespacedConfigMapAsync(
                        existing.Metadata.Name,
                        request.Namespace,
                        body: OnlyIfUnchanged(existing.Metadata),
                        cancellationToken: cancellationToken))),
            ("Secret",
                () => DeleteOwnedAsync(
                    () => ReadIfExistsAsync(() => kubernetes.CoreV1.ReadNamespacedSecretAsync(
                        tlsSecretName,
                        request.Namespace,
                        cancellationToken: cancellationToken)),
                    existing => existing.Metadata.Annotations?.TryGetValue(
                        CertificateNameAnnotation,
                        out var certificate) == true && certificate == tlsSecretName,
                    existing => kubernetes.CoreV1.DeleteNamespacedSecretAsync(
                        existing.Metadata.Name,
                        request.Namespace,
                        body: OnlyIfUnchanged(existing.Metadata),
                        cancellationToken: cancellationToken))),
        ];

        List<string> foreign = [];
        foreach (var (kind, deleteOwned) in objects)
            if (!await deleteOwned())
                foreign.Add(kind);

        return foreign.Count == 0
            ? new WebServiceKubernetesDeleted()
            : new WebServiceKubernetesOwnershipConflict(ConflictMessage(string.Join(", ", foreign)));

        bool Owns(IKubernetesObject<V1ObjectMeta> existing) =>
            KubernetesWorkloadObservation.Owns(existing.Metadata, request.Identity);
    }

    private static WebServiceKubernetesApplyRejected ApplyConflict(string kind) =>
        new(OwnershipConflictCode, ConflictMessage(kind));

    private static string ConflictMessage(string kinds) =>
        $"Another resource owns an object with the name of this web service: {kinds}.";

    private static V1DeleteOptions OnlyIfUnchanged(V1ObjectMeta metadata) => new()
    {
        Preconditions = new V1Preconditions
        {
            Uid = metadata.Uid,
            ResourceVersion = metadata.ResourceVersion,
        },
    };

    /// <summary>Returns false when the object belongs to something else and was not deleted.</summary>
    private static async Task<bool> DeleteOwnedAsync<T>(
        Func<Task<T?>> read,
        Func<T, bool> owns,
        Func<T, Task> delete)
        where T : class, IKubernetesObject<V1ObjectMeta>
    {
        for (var attempt = 1;; attempt++)
        {
            if (await read() is not { } existing)
                return true;
            if (!owns(existing))
                return false;

            try
            {
                await KubernetesExtensions.DeleteIfExistsAsync(() => delete(existing));
                return true;
            }
            catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.Conflict &&
                                                    attempt < MaximumDeleteAttempts)
            {
                // The object changed after the check, for example its status, so check it again.
            }
        }
    }

    /// <summary>Returns false when another resource owns the Service with this name.</summary>
    private static Task<bool> DeleteOwnedServiceAsync(
        IKubernetes kubernetes,
        string name,
        string namespaceName,
        WorkloadIdentityLabels identity,
        CancellationToken cancellationToken) => DeleteOwnedAsync(
        () => ReadIfExistsAsync(() => kubernetes.CoreV1.ReadNamespacedServiceAsync(
            name,
            namespaceName,
            cancellationToken: cancellationToken)),
        existing => KubernetesWorkloadObservation.Owns(existing.Metadata, identity),
        existing => kubernetes.CoreV1.DeleteNamespacedServiceAsync(
            existing.Metadata.Name,
            namespaceName,
            body: OnlyIfUnchanged(existing.Metadata),
            cancellationToken: cancellationToken));

    private static async Task<T?> ReadIfExistsAsync<T>(Func<Task<T>> read)
        where T : class
    {
        try
        {
            return await read();
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static async Task ApplyUnversionedAutoscalerAsync(
        IKubernetes kubernetes,
        WebServiceInKubernetes service,
        CancellationToken ct)
    {
        var failure = await ApplyAutoscalerAsync(kubernetes, new AutoscalerApplyRequest(service, null, null), ct);
        if (failure is not null)
            throw new InvalidOperationException(failure.Message);
    }

    private static async Task<WebServiceKubernetesApplyRejected?> ValidateAutoscalerAsync(
        IKubernetes kubernetes,
        AutoscalerApplyRequest request,
        CancellationToken ct)
    {
        var service = request.Service;
        var cleanup = new WebServiceKubernetesCleanup(
            service.WebService.Name,
            service.Namespace,
            service.PlacementIdentity);
        var current = await ReadAutoscalerAsync(kubernetes, cleanup, ct);
        return current is not null && (!OwnsAutoscaler(current, cleanup) ||
            !IsAutoscalerGenerationCurrent(current, request.Metadata))
            ? new WebServiceKubernetesApplyRejected(
                "AutoscalerOwnershipConflict",
                "A newer or unowned autoscaler cannot be changed.")
            : null;
    }

    private static async Task<WebServiceKubernetesApplyRejected?> ApplyAutoscalerAsync(
        IKubernetes kubernetes,
        AutoscalerApplyRequest request,
        CancellationToken ct)
    {
        var service = request.Service;
        var cleanup = new WebServiceKubernetesCleanup(
            service.WebService.Name,
            service.Namespace,
            service.PlacementIdentity);
        var desired = service.ToHorizontalPodAutoscaler(request.Metadata);
        var existing = await ReadAutoscalerAsync(kubernetes, cleanup, ct);
        if (existing is not null && (!OwnsAutoscaler(existing, cleanup) ||
                !IsAutoscalerGenerationCurrent(existing, request.Metadata)))
            return new WebServiceKubernetesApplyRejected(
                "AutoscalerOwnershipConflict",
                "A newer or unowned autoscaler cannot be changed.");

        if (request.IsCurrentGeneration is not null && !await request.IsCurrentGeneration(ct))
            return new WebServiceKubernetesApplyRejected(
                "DeploymentGenerationSuperseded",
                "A newer generation superseded autoscaling reconciliation.");

        if (desired is null)
        {
            if (existing is not null)
                await DeleteAutoscalerAsync(kubernetes, existing, ct);

            return null;
        }

        V2HorizontalPodAutoscaler written;
        if (existing is null)
        {
            written = await kubernetes.AutoscalingV2.CreateNamespacedHorizontalPodAutoscalerAsync(
                desired,
                service.Namespace,
                cancellationToken: ct);
        }
        else
        {
            desired.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
            written = await kubernetes.AutoscalingV2.ReplaceNamespacedHorizontalPodAutoscalerAsync(
                desired,
                desired.Metadata.Name,
                service.Namespace,
                cancellationToken: ct);
        }

        if (request.IsCurrentGeneration is null || await request.IsCurrentGeneration(ct))
            return null;

        await DeleteAutoscalerAsync(kubernetes, written, ct);
        return new WebServiceKubernetesApplyRejected(
            "DeploymentGenerationSuperseded",
            "A newer generation superseded autoscaling reconciliation.");
    }

    private static bool IsAutoscalerGenerationCurrent(
        V2HorizontalPodAutoscaler existing,
        WebServiceDeploymentMetadata? metadata)
    {
        if (metadata is null)
            return true;

        var key = metadata is WebServiceResourceDeploymentMetadata
            ? PoleMetadataKeys.DeploymentGeneration
            : WebServiceInKubernetes.RevisionAnnotation;
        var requested = metadata is WebServiceResourceDeploymentMetadata placement
            ? placement.DesiredGeneration
            : metadata.Revision;
        return existing.Metadata.Annotations is not null &&
            existing.Metadata.Annotations.TryGetValue(key, out var raw) && long.TryParse(
                raw,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var generation) && generation <= requested;
    }

    private static Task<V2HorizontalPodAutoscaler?> ReadAutoscalerAsync(
        IKubernetes kubernetes,
        WebServiceKubernetesCleanup request,
        CancellationToken ct) => ReadIfExistsAsync(() =>
        kubernetes.AutoscalingV2.ReadNamespacedHorizontalPodAutoscalerAsync(
            WebServiceInKubernetes.BuildAutoscalerName(request.Name),
            request.Namespace,
            cancellationToken: ct));

    private static bool OwnsAutoscaler(V2HorizontalPodAutoscaler existing, WebServiceKubernetesCleanup request) =>
        existing.Metadata?.NamespaceProperty == request.Namespace && !string.IsNullOrEmpty(existing.Metadata.Uid) &&
        !string.IsNullOrEmpty(existing.Metadata.ResourceVersion) && existing.Metadata.Labels is not null &&
        request.Identity
            .ToDictionary()
            .All(pair => existing.Metadata.Labels.TryGetValue(pair.Key, out var value) && value == pair.Value) &&
        existing.Spec?.ScaleTargetRef is { ApiVersion: "apps/v1", Kind: "Deployment" } target &&
        target.Name == WebServiceInKubernetes.BuildDeploymentName(request.Name);

    private static async Task DeleteAutoscalerAsync(
        IKubernetes kubernetes,
        V2HorizontalPodAutoscaler existing,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(existing.Metadata.Uid) || string.IsNullOrEmpty(existing.Metadata.ResourceVersion))
            throw new InvalidOperationException("Autoscaler deletion requires its exact Kubernetes identity.");

        try
        {
            await kubernetes.AutoscalingV2.DeleteNamespacedHorizontalPodAutoscalerAsync(
                existing.Metadata.Name,
                existing.Metadata.NamespaceProperty,
                body: new V1DeleteOptions
                {
                    Preconditions = new V1Preconditions
                    {
                        Uid = existing.Metadata.Uid,
                        ResourceVersion = existing.Metadata.ResourceVersion,
                    },
                },
                cancellationToken: ct);
        }
        catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        for (var attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                var remaining = await kubernetes.AutoscalingV2.ReadNamespacedHorizontalPodAutoscalerAsync(
                    existing.Metadata.Name,
                    existing.Metadata.NamespaceProperty,
                    cancellationToken: ct);
                if (remaining.Metadata.Uid != existing.Metadata.Uid)
                    throw new InvalidOperationException("The autoscaler identity changed during deletion.");
            }
            catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }

        throw new InvalidOperationException("Autoscaler deletion has not completed.");
    }

    private static void PreserveDeploymentScale(
        V1Deployment desired,
        V1Deployment existing,
        WebServiceInKubernetes service)
    {
        if (existing.Metadata?.Labels is null || !service.PlacementIdentity
                .ToDictionary()
                .All(pair => existing.Metadata.Labels.TryGetValue(pair.Key, out var value) && value == pair.Value))
            throw new InvalidOperationException("An unowned Deployment cannot be replaced.");

        desired.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
        if (service.WebService.Spec.Autoscaling is not null)
            desired.Spec.Replicas = existing.Spec.Replicas;
    }

    private static async Task<WebServiceKubernetesApplyRejected?> ApplyIngressAsync(
        IKubernetes kubernetes,
        WebServiceInKubernetes webService,
        V1Ingress desired,
        WebServiceDeploymentMetadata deploymentMetadata,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? isCurrentGeneration)
    {
        if (isCurrentGeneration is not null && !await isCurrentGeneration(cancellationToken))
            return new WebServiceKubernetesApplyRejected(
                "DeploymentGenerationSuperseded",
                "A newer deployment generation superseded this ingress apply.");
        try
        {
            var created = await kubernetes.NetworkingV1.CreateNamespacedIngressAsync(
                desired,
                webService.Namespace,
                cancellationToken: cancellationToken);
            return await RejectSupersededIngressWriteAsync(
                kubernetes,
                webService,
                desired.Metadata.Name,
                created,
                cancellationToken,
                isCurrentGeneration);
        }
        catch (HttpOperationException exception) when (exception.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            // An existing same-name ingress must be read and fenced before replacement.
        }

        var existing = await kubernetes.NetworkingV1.ReadNamespacedIngressAsync(
            desired.Metadata.Name,
            webService.Namespace,
            cancellationToken: cancellationToken);
        if (!IsOwnedIngress(existing, webService) ||
            !TryGetDeploymentGeneration(existing, out var existingGeneration) ||
            existingGeneration > GetDesiredGeneration(deploymentMetadata))
            return new WebServiceKubernetesApplyRejected(
                "IngressOwnershipConflict",
                "A newer or unowned ingress cannot be replaced by this deployment generation.");
        if (isCurrentGeneration is not null && !await isCurrentGeneration(cancellationToken))
            return new WebServiceKubernetesApplyRejected(
                "DeploymentGenerationSuperseded",
                "A newer deployment generation superseded this ingress replacement.");

        desired.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
        var replaced = await kubernetes.NetworkingV1.ReplaceNamespacedIngressAsync(
            desired,
            desired.Metadata.Name,
            webService.Namespace,
            cancellationToken: cancellationToken);
        return await RejectSupersededIngressWriteAsync(
            kubernetes,
            webService,
            desired.Metadata.Name,
            replaced,
            cancellationToken,
            isCurrentGeneration);
    }

    private static async Task<WebServiceKubernetesApplyRejected?> RejectSupersededIngressWriteAsync(
        IKubernetes kubernetes,
        WebServiceInKubernetes webService,
        string ingressName,
        V1Ingress written,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? isCurrentGeneration)
    {
        if (isCurrentGeneration is null || await isCurrentGeneration(cancellationToken))
            return null;

        var uid = written.Metadata?.Uid;
        var resourceVersion = written.Metadata?.ResourceVersion;
        if (!string.IsNullOrWhiteSpace(uid) && !string.IsNullOrWhiteSpace(resourceVersion))
            try
            {
                await kubernetes.NetworkingV1.DeleteNamespacedIngressAsync(
                    ingressName,
                    webService.Namespace,
                    body: new V1DeleteOptions
                    {
                        Preconditions = new V1Preconditions
                        {
                            Uid = uid,
                            ResourceVersion = resourceVersion,
                        },
                    },
                    cancellationToken: cancellationToken);
            }
            catch (HttpOperationException exception) when (exception.Response?.StatusCode is HttpStatusCode.NotFound
                                                               or HttpStatusCode.Conflict)
            {
                // A newer generation has already removed or changed this exact ingress.
            }

        return new WebServiceKubernetesApplyRejected(
            "DeploymentGenerationSuperseded",
            "A newer deployment generation superseded this ingress write.");
    }

    private static bool IsOwnedIngress(V1Ingress ingress, WebServiceInKubernetes webService)
    {
        if (ingress.Metadata?.Labels is null)
            return false;
        var expected = webService.PlacementIdentity.ToDictionary();
        return expected.All(pair =>
            ingress.Metadata.Labels.TryGetValue(pair.Key, out var value) &&
            string.Equals(value, pair.Value, StringComparison.Ordinal));
    }

    private static bool TryGetDeploymentGeneration(V1Ingress ingress, out long generation)
    {
        generation = 0;
        return ingress.Metadata.Annotations is not null &&
            ingress.Metadata.Annotations.TryGetValue(PoleMetadataKeys.DeploymentGeneration, out var value) &&
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out generation);
    }

    private static long GetDesiredGeneration(WebServiceDeploymentMetadata metadata) =>
        metadata is WebServiceResourceDeploymentMetadata deployment
            ? deployment.DesiredGeneration
            : throw new InvalidOperationException(
                "Resource ingress reconciliation requires a resource deployment generation.");

    /// <summary>Returns false when the existing object belongs to something else and was not replaced.</summary>
    private static async Task<bool> CreateOrReplaceAsync(Func<Task> createCall, Func<Task<bool>> replaceOwnedCall)
    {
        try
        {
            await createCall();
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            return await replaceOwnedCall();
        }
    }

    private static void PreserveServiceOwnedFields(V1Service desired, V1Service existing)
    {
        desired.Metadata.ResourceVersion = existing.Metadata.ResourceVersion;
        desired.Spec.ClusterIP = existing.Spec.ClusterIP;
        desired.Spec.ClusterIPs = existing.Spec.ClusterIPs;
        desired.Spec.HealthCheckNodePort = existing.Spec.HealthCheckNodePort;
    }

    private sealed record AutoscalerApplyRequest(
        WebServiceInKubernetes Service,
        WebServiceDeploymentMetadata? Metadata,
        Func<CancellationToken, Task<bool>>? IsCurrentGeneration
    );
}
