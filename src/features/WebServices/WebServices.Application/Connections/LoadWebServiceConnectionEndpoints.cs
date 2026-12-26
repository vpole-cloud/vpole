// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Kubernetes;
using Pole.Features.WebServices.Application.Mongo;
using Pole.Features.WebServices.Domain;
using Pole.Workloads;

namespace Pole.Features.WebServices.Application.Connections;

internal sealed class MongoLoadWebServiceConnectionEndpoints(
    IMongoCollection<WebService> services
) : IResourceConnectionDestinationCapability, IResourceConnectionDestinationNameCapability
{
    public ResourceTypeId ResourceType => WebServiceResourceDeployment.ResourceType;

    public async Task<LoadResourceConnectionEndpointsOutcome> LoadAsync(
        LoadResourceConnectionDestinationRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken = default)
    {
        if (!session.IsInTransaction)
            throw new InvalidOperationException("Connection endpoint lookup requires a transaction.");
        var resource = await services.Find(session, WebServiceFilters.ById(request.TenantId, request.ResourceId))
            .FirstOrDefaultAsync(cancellationToken);
        if (resource is null)
            return new ResourceConnectionDestinationMissing();
        if (resource.Lifecycle is DeletingWebServiceLifecycle)
            return new ResourceConnectionDestinationDeleting();
        return Endpoints(resource);
    }

    public async Task<IReadOnlyDictionary<string, ResourceConnectionEndpointsFound>> LoadAvailableAsync(
        string tenantId,
        IReadOnlyCollection<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        if (resourceIds.Count == 0)
            return new Dictionary<string, ResourceConnectionEndpointsFound>();
        var resources = await services.Find(WebServiceFilters.ByIds(tenantId, resourceIds))
            .ToListAsync(cancellationToken);
        return resources.Where(resource => resource.Lifecycle is not DeletingWebServiceLifecycle)
            .ToDictionary(resource => resource.Id, Endpoints, StringComparer.Ordinal);
    }

    public string Kind => "webservice";

    public async Task<string?> ResolveResourceIdAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        var matches = await services.Find(WebServiceFilters.ByTechnicalName(tenantId, name))
            .Limit(2)
            .ToListAsync(cancellationToken);
        return ResourceConnectionNameResolution.ResolveUniqueResourceId(
            matches,
            resource => resource.Lifecycle is not DeletingWebServiceLifecycle,
            resource => resource.Id);
    }

    private static ResourceConnectionEndpointsFound Endpoints(WebService resource)
    {
        var serviceName = WebServiceInKubernetes.AcceptsName(resource.Name)
            ? WebServiceInKubernetes.BuildServiceName(resource.Name)
            : null;
        // A service stored before its name was checked can have a name that no Kubernetes Service can have.
        return new ResourceConnectionEndpointsFound(
            ResourceTechnicalName.IsValid(serviceName)
                ? WebServiceConnectionEndpointCatalog.FromConfig(resource.Spec.Config, serviceName!)
                : []);
    }
}
