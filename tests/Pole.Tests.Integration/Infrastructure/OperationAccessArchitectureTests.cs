// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.WebServices.Application;
using System.Text.Json;
using Pole.Features.Functions.Application;
using Pole.Features.Core.Multitenancy;
using Pole.Features.RedisServices.Application.Common;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Telemetry.Contracts;
using Pole.Features.WebServices.Application.Common;
using Pole.Testing;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     Every Mediator request of the production features declares exactly one access classification, including
///     requests that a handler constructs itself and the endpoint convention therefore cannot see.
/// </summary>
public sealed class OperationAccessArchitectureTests
{
    private static readonly TenantPermissionCatalog Catalog = new(ProductionFeatures.PermissionSets);

    /// <summary>The locators the production DI composition registers, not merely the ones implemented.</summary>
    private static readonly ResourceGroupLocators Locators = ProductionFeatures.Locators;

    [Fact]
    public void Every_production_request_declares_its_access()
    {
        Assert.NotEmpty(ProductionFeatures.MediatorRequests);
        var errors = ProductionFeatures.MediatorRequests
            .Select(type => OperationAccess.Validate(type, Catalog, Locators))
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors));
    }

    /// <summary>Discovery reaches every feature Application project, and no other feature assembly defines a request.</summary>
    [Fact]
    public void Discovery_covers_every_feature_application_assembly()
    {
        var features = Path.Combine(RepositoryRoot(), "src", "features");
        var expected = Directory.GetDirectories(features)
            .SelectMany(feature => Directory.GetDirectories(feature, "*.Application"))
            .Select(project => "Pole.Features." + Path.GetFileName(project))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var discovered = ProductionFeatures.ApplicationAssemblies
            .Select(assembly => assembly.GetName().Name!)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, discovered);

        var outside = AppDomain.CurrentDomain
            .GetAssemblies()
            .Where(assembly => assembly.GetName().Name is { } name &&
                name.StartsWith("Pole.Features.", StringComparison.Ordinal) &&
                !name.EndsWith(".Application", StringComparison.Ordinal))
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsAbstract: false, IsInterface: false } && type.GetInterfaces()
                .Any(candidate => candidate.IsGenericType &&
                    candidate.GetGenericTypeDefinition() == typeof(Pole.Mediator.IMediatorRequest<>)))
            .Select(type => type.FullName)
            .ToArray();
        Assert.Empty(outside);
    }

    [Fact]
    public void Every_implemented_locator_is_registered_in_production()
    {
        var implemented = ProductionFeatures.ApplicationAssemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsAbstract: false, IsInterface: false })
            .SelectMany(type => type.GetInterfaces())
            .Where(type => type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(IResourceGroupLocator<>) ||
                type.GetGenericTypeDefinition() == typeof(IMultiGroupResourceLocator<>)))
            .Select(type => type.GetGenericArguments()[0])
            .ToArray();
        Assert.NotEmpty(implemented);
        Assert.All(
            implemented,
            resource => Assert.True(
                Locators.Contains(resource),
                $"The locator for '{resource.FullName}' is implemented but not registered in production."));
    }

    [Fact]
    public void Every_named_resource_type_maps_to_resource_group_permissions()
    {
        Assert.Empty(Locators.Validate(Catalog));
    }

    /// <summary>
    ///     A change names every Secret of its consumer, and a read shows these names. So a role that changes or reads the
    ///     consumer has to read Secrets too, or it could not save what it did not touch.
    /// </summary>
    [Theory]
    [InlineData(FunctionsPermissions.Write)]
    [InlineData(FunctionsPermissions.Read)]
    [InlineData(WebServicesPermissions.Write)]
    [InlineData(WebServicesPermissions.Read)]
    public void Every_role_of_a_secret_consumer_reads_secrets(string permission)
    {
        var granted = Enum.GetValues<TenantRole>().Where(role => Find(permission).IsGrantedTo(role)).ToArray();

        Assert.NotEmpty(granted);
        Assert.All(granted, role => Assert.True(Find(SecretsPermissions.Read).IsGrantedTo(role), $"{role}"));
        Assert.Equal(Find(SecretsPermissions.Read).Scope, Find(permission).Scope);

        static TenantPermission Find(string id) => Catalog.Permissions.Single(item => item.Id == id);
    }

    /// <summary>A Secret binding needs write access to its consumer, so every consumer type must be locatable by name.</summary>
    [Fact]
    public void Every_secret_consumer_type_has_a_named_resource_group_locator()
    {
        var consumers = ProductionFeatures.ProductionRegistrations
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<SecretDeclarationConsumer>()
            .Select(consumer => consumer.ResourceType.Value)
            .ToArray();

        Assert.NotEmpty(consumers);
        Assert.All(
            consumers,
            type => Assert.True(
                Locators.FindNamed(type) is not null,
                $"Secret consumer type '{type}' has no named resource-group locator."));
    }

    /// <summary>
    ///     A binding stays in the group of its Secret and its name often contains the name of the consumer. The usage of
    ///     a Secret returns that name to every reader of the Secret, so each of them must be able to read the consumer.
    /// </summary>
    [Fact]
    public void Every_reader_of_a_secret_can_read_the_resources_that_use_it()
    {
        var consumers = DeclaredResourceTypes().Select(type => Locators.FindNamed(type)!.Named!).ToArray();

        Assert.NotEmpty(consumers);
        Assert.Equal(TenantPermissionScope.ResourceGroup, Catalog.ScopeOf(SecretsPermissions.Read));
        Assert.All(
            consumers,
            consumer =>
            {
                Assert.Equal(TenantPermissionScope.ResourceGroup, Catalog.ScopeOf(consumer.ReadPermission));
                Assert.All(
                    Enum.GetValues<TenantRole>().Where(role => Catalog.Grants(role, SecretsPermissions.Read)),
                    role => Assert.True(
                        Catalog.Grants(role, consumer.ReadPermission),
                        $"{role} reads a Secret but not its consumer '{consumer.Name}'."));
            });
    }

    /// <summary>
    ///     Resource types that are not resource registrations. Every other resource type a feature declares may be
    ///     registered in a group, and a request can then name it by its type or kind.
    /// </summary>
    private static readonly string[] NotRegistrableResourceTypes = [];

    /// <summary>
    ///     A request can name any registered resource by its type or kind, such as the end of a connection or the
    ///     consumer of a Secret. Production code registers resources only under a resource type it declares as a static
    ///     <see cref="Pole.Workloads.ResourceTypeId" /> member, so every such type needs a named locator; otherwise the
    ///     request would be rejected as an unknown type.
    /// </summary>
    [Fact]
    public void Every_declared_resource_type_has_a_named_resource_group_locator()
    {
        var declared = DeclaredResourceTypes().Except(NotRegistrableResourceTypes, StringComparer.Ordinal).ToArray();

        // An exact set: a new type forces a review, and a discovery that finds nothing cannot pass.
        Assert.Equal(
            [
                "pole/backup-destination", "pole/function-app", "pole/postgresql", "pole/redis",
                "pole/resource-connection", "pole/seaweedfs", "pole/secret", "pole/telemetry-destination",
                "pole/web-service",
            ],
            declared.Order(StringComparer.Ordinal));
        Assert.All(
            declared,
            type => Assert.True(
                Locators.FindNamed(type) is not null,
                $"Resource type '{type}' has no named resource-group locator."));
    }

    /// <summary>
    ///     The registered type states its manifest kind once. Features that keep a list of kinds must agree with it, and
    ///     a kind that a request can already give is found by name.
    /// </summary>
    [Fact]
    public void Every_named_resource_type_states_the_kind_that_other_features_use()
    {
        Assert.Equal(
            [
                "BackupDestination=pole/backup-destination", "FunctionApp=pole/function-app",
                "PostgresCluster=pole/postgresql", "RedisService=pole/redis",
                "ResourceConnection=pole/resource-connection", "SeaweedFSService=pole/seaweedfs",
                "Secret=pole/secret", "TelemetryDestination=pole/telemetry-destination", "WebService=pole/web-service",
            ],
            Locators.NamedTypes.Select(type => $"{type.Kind}={type.Name}").Order(StringComparer.Ordinal));

        var registered = ProductionFeatures.ProductionRegistrations
            .Select(descriptor => descriptor.ImplementationInstance)
            .ToArray();
        var used = registered.OfType<SecretDeclarationConsumer>()
            .Select(consumer => (consumer.Kind, Type: consumer.ResourceType.Value))
            .Concat(
                registered.OfType<BindableTelemetryResource>()
                    .Select(resource => (Kind: resource.DeclarationKind, Type: resource.ResourceType.Value)))
            .ToArray();
        Assert.NotEmpty(used);
        Assert.All(used, item => Assert.Equal(item.Type, Locators.FindKind(item.Kind)?.Named?.Name));

        var ends = registered.OfType<ResourceConnectionSourceCapability>()
            .Select(source => source.ResourceType.Value)
            .Append("pole/seaweedfs")
            .ToArray();
        Assert.All(
            ends,
            type => Assert.True(
                Locators.FindNamed(type) is { FindsByName: true },
                $"Connections start or end at '{type}', which no locator finds by name."));
    }

    /// <summary>The collector chart gathers exactly what the features declare, by the type label of their pods.</summary>
    [Fact]
    public async Task The_collector_chart_gathers_the_declared_telemetry_sources()
    {
        var typeLabels = new Dictionary<string, string>
        {
            ["FunctionApp"] = "function-app",
            ["PostgresCluster"] = "Postgres",
            ["RedisService"] = RedisResourceDeployment.KubernetesResourceTypeLabel,
            ["SeaweedFSService"] = SeaweedFSResourceDeployment.KubernetesResourceTypeLabel,
            ["WebService"] = WebServiceResourceDeployment.KubernetesResourceTypeLabel,
        };
        var declared = ProductionFeatures.ProductionRegistrations
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<BindableTelemetryResource>()
            .ToDictionary(
                resource => typeLabels[resource.DeclarationKind],
                resource => (Logs: LogContainers(resource.Sources.Logs), Metrics: Endpoints(resource.Sources.Metrics)));
        var path = Path.Combine(
            RepositoryPaths.FindRoot(),
            "infrastructure",
            "telemetry-collector",
            "files",
            "sources.json");
        using var chart = JsonDocument.Parse(await File.ReadAllTextAsync(path));

        Assert.Equal(declared.Keys.Order(), chart.RootElement.EnumerateObject().Select(type => type.Name).Order());
        foreach (var type in chart.RootElement.EnumerateObject())
        {
            Assert.Equal(declared[type.Name].Logs, Values(type.Value, "logs"));
            Assert.Equal(declared[type.Name].Metrics, Values(type.Value, "metrics"));
        }

        return;

        static string[] Values(JsonElement type, string property) =>
        [
            .. type.GetProperty(property).EnumerateArray().Select(value => value.GetString()!)
        ];

        static string[] LogContainers(TelemetryLogSource source) => source switch
        {
            EveryContainerLogs => ["*"],
            NamedContainerLogs(var containers) => [.. containers],
        };

        // Web services have their own scrape rule, because path and port are a setting of each one.
        static string[] Endpoints(TelemetryMetricsSource source) => source switch
        {
            NoMetricsEndpoints or MetricsEndpointsPerResource => [],
            FixedMetricsEndpoints(var endpoints) =>
                [.. endpoints.Select(endpoint => $"{endpoint.Container};{endpoint.PortName}")],
        };
    }

    /// <summary>What a collector may gather from each service kind. A change here changes what tenants' destinations get.</summary>
    [Fact]
    public void Every_service_kind_declares_its_telemetry_sources()
    {
        var registered = ProductionFeatures.ProductionRegistrations
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<BindableTelemetryResource>()
            .ToDictionary(resource => resource.DeclarationKind, resource => Describe(resource.Sources));

        Assert.Equal(
            new Dictionary<string, string>
            {
                ["FunctionApp"] = "logs: function-agent; metrics: none; traces: True",
                ["PostgresCluster"] = "logs: postgres; metrics: postgres/metrics:9187/metrics; traces: False",
                ["RedisService"] = "logs: redis; metrics: metrics/metrics:9121/metrics; traces: False",
                ["SeaweedFSService"]
                    = "logs: master, volume, filer, s3; metrics: master/master-metrics:9324/metrics, " +
                    "volume/volume-metrics:9325/metrics, filer/filer-metrics:9326/metrics, " +
                    "s3/s3-metrics:9327/metrics; traces: False",
                ["WebService"] = "logs: every container; metrics: per resource; traces: True",
            },
            registered);

        static string Describe(TelemetrySources sources)
        {
            Assert.True(sources.Signals is { Logs: true, Metrics: true });
            var logs = sources.Logs switch
            {
                EveryContainerLogs => "every container",
                NamedContainerLogs(var containers) => string.Join(", ", containers),
            };
            var metrics = sources.Metrics switch
            {
                NoMetricsEndpoints => "none",
                MetricsEndpointsPerResource => "per resource",
                FixedMetricsEndpoints(var endpoints) => string.Join(
                    ", ",
                    endpoints.Select(item => $"{item.Container}/{item.PortName}:{item.Port}{item.Path}")),
            };
            return $"logs: {logs}; metrics: {metrics}; traces: {sources.Signals.Traces}";
        }
    }

    /// <summary>
    ///     A typed additional target, <c>ResourceTarget.Of&lt;TResource&gt;(id, permission)</c>, is checked only when a
    ///     request runs. Every use in production code names a resource with a registered locator and a declared
    ///     resource-group permission, written as a <c>Permissions</c> member so this check can resolve it.
    /// </summary>
    [Fact]
    public void Every_typed_additional_target_has_a_locator_and_a_resource_group_permission()
    {
        var sources = Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "features"), "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) ||
                path.EndsWith(".fs", StringComparison.Ordinal))
            .Where(path =>
                !path.Contains(
                    $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                    StringComparison.Ordinal) &&
                !path.Contains(
                    $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                    StringComparison.Ordinal) && !path.Contains(".Tests", StringComparison.Ordinal))
            .Select(path => (Path: path, Text: File.ReadAllText(path)))
            .ToArray();
        // Every occurrence must parse, so a use written in another shape fails instead of being skipped.
        foreach (var source in sources)
            Assert.True(
                TypedTargetOccurrence.Count(source.Text) == TypedTarget.Count(source.Text),
                $"{source.Path}: write each ResourceTarget.Of<T>(id, <Feature>Permissions.<Name>) on one call so this check can verify it.");
        var uses = sources.SelectMany(source =>
                TypedTarget.Matches(source.Text)
                    .Select(match => (source.Path, Resource: match.Groups["resource"].Value,
                        Permission: match.Groups["permission"].Value)))
            .ToArray();
        Assert.NotEmpty(uses);

        var types = ProductionFeatures.ApplicationAssemblies
            .SelectMany(FeatureAssemblies)
            .Distinct()
            .SelectMany(assembly => assembly.GetTypes())
            .ToArray();
        foreach (var use in uses)
        {
            var resource = Assert.Single(types, type => type.Name == use.Resource && type.IsPublic);
            Assert.True(Locators.Contains(resource), $"{use.Path}: '{resource.FullName}' has no registered locator.");
            var parts = use.Permission.Split('.');
            Assert.True(parts.Length == 2, $"{use.Path}: write the permission as '<Feature>Permissions.<Name>'.");
            var owner = Assert.Single(types, type => type.Name == parts[0]);
            var permission = (string?)owner.GetField(parts[1])?.GetValue(null) ??
                (string?)owner.GetProperty(parts[1])?.GetValue(null);
            Assert.True(
                permission is not null && Catalog.ScopeOf(permission) == TenantPermissionScope.ResourceGroup,
                $"{use.Path}: '{use.Permission}' is not a declared resource-group permission.");
        }
    }

    private static readonly System.Text.RegularExpressions.Regex TypedTargetOccurrence = new(
        @"ResourceTarget\.Of<",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex TypedTarget = new(
        @"ResourceTarget\.Of<(?<resource>\w+)>\(\s*[^,()]+(?:\([^()]*\))?\s*,\s*(?<permission>[\w.]+)\s*\)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static IEnumerable<System.Reflection.Assembly> FeatureAssemblies(System.Reflection.Assembly application) =>
        application.GetReferencedAssemblies()
            .Where(reference => reference.Name?.StartsWith("Pole.Features.", StringComparison.Ordinal) == true)
            .Select(System.Reflection.Assembly.Load)
            .Append(application);

    private static IEnumerable<string> DeclaredResourceTypes()
    {
        const System.Reflection.BindingFlags members = System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.DeclaredOnly;
        return ProductionFeatures.ApplicationAssemblies
            .SelectMany(FeatureAssemblies)
            .Distinct()
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => !type.ContainsGenericParameters)
            .SelectMany(type => type.GetProperties(members)
                .Where(property => property.PropertyType == typeof(Pole.Workloads.ResourceTypeId) &&
                    property.GetIndexParameters().Length == 0 && property.GetMethod is not null)
                .Select(property => property.GetValue(null))
                .Concat(
                    type.GetFields(members)
                        .Where(field => field.FieldType == typeof(Pole.Workloads.ResourceTypeId))
                        .Select(field => field.GetValue(null))))
            .OfType<Pole.Workloads.ResourceTypeId>()
            .Select(type => type.Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    [Fact]
    public void Every_implemented_stored_target_resolver_is_registered_in_production()
    {
        var implemented = ProductionFeatures.ApplicationAssemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsAbstract: false, IsInterface: false })
            .SelectMany(type => type.GetInterfaces())
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IStoredResourceTargets<>))
            .Select(type => type.GetGenericArguments()[0])
            .ToArray();
        Assert.All(
            implemented,
            operation => Assert.True(
                Locators.ResolvesStoredTargets(operation),
                $"The stored-target resolver for '{operation.FullName}' is implemented but not registered in production."));
    }

    /// <summary>
    ///     Every operation with a resource-group permission declares exactly one target: there is no feature-level
    ///     fallback to the tenant role, and the Mediator fails closed on an undeclared operation.
    /// </summary>
    [Fact]
    public void Every_resource_group_scoped_request_declares_exactly_one_target()
    {
        var undeclared = ProductionFeatures.MediatorRequests
            .Where(type => TenantPermissionDeclarations.Of(type) is { } permission &&
                Catalog.ScopeOf(permission) == TenantPermissionScope.ResourceGroup &&
                ResourceGroupDeclarations.Of(type).Count != 1)
            .Select(type => type.FullName!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(undeclared.Length == 0, string.Join(Environment.NewLine, undeclared));
        Assert.Null(typeof(OperationAccess).GetProperty("ResourceGroupTargetsPending"));
    }

    /// <summary>
    ///     A Tenant-scoped operation is visible to tenant-wide roles only. Each one is reviewed and classified as a
    ///     tenant object, a tenant-wide view or a subject-bound operation, so a new one cannot bypass the review.
    /// </summary>
    [Fact]
    public void Every_tenant_scoped_request_is_classified()
    {
        var tenantScoped = ProductionFeatures.MediatorRequests
            .Where(type => OperationAccess.Of(type) is [OperationAccessKind.Tenant] &&
                TenantPermissionDeclarations.Of(type) is { } permission &&
                Catalog.ScopeOf(permission) == TenantPermissionScope.Tenant)
            .Select(type => type.FullName!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(tenantScoped);
        var unclassified = tenantScoped.Except(TenantScopedOperationClassification.Reviewed.Keys).ToArray();
        var stale = TenantScopedOperationClassification.Reviewed.Keys.Except(tenantScoped).ToArray();
        Assert.True(
            unclassified.Length == 0 && stale.Length == 0,
            "Unclassified Tenant-scoped requests:" + Environment.NewLine +
            string.Join(Environment.NewLine, unclassified) + Environment.NewLine +
            "Classified requests that are not Tenant-scoped:" + Environment.NewLine +
            string.Join(Environment.NewLine, stale));
    }

    /// <summary>An any-member operation skips every role check, so each one is reviewed for what it can reveal.</summary>
    [Fact]
    public void Every_any_member_request_is_reviewed()
    {
        var anyMember = ProductionFeatures.MediatorRequests
            .Where(type => TenantPermissionDeclarations.Of(type) is { } permission &&
                Catalog.ScopeOf(permission) == TenantPermissionScope.AnyMember)
            .Select(type => type.FullName!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(TenantScopedOperationClassification.AnyMember.Order(StringComparer.Ordinal), anyMember);
    }

    [Fact]
    public void Every_resource_group_scoped_web_services_request_declares_its_target()
    {
        var requests = ProductionFeatures.MediatorRequests
            .Where(type => type.Assembly.GetName().Name == "Pole.Features.WebServices.Application" &&
                TenantPermissionDeclarations.Of(type) is { } permission &&
                Catalog.ScopeOf(permission) == TenantPermissionScope.ResourceGroup)
            .ToArray();
        Assert.NotEmpty(requests);

        foreach (var request in requests)
        {
            var declaration = Assert.Single(ResourceGroupDeclarations.Of(request));
            var expected = request.Name switch
            {
                "GetWebServicesRequest" => new ResourceGroupDeclaration(ResourceGroupDeclarationKind.ReadScopedList),
                "CreateWebService" or "PrepareWebService" => new ResourceGroupDeclaration(
                    ResourceGroupDeclarationKind.ResourceGroupByName),
                "AddWebServiceHostnameRequest" or "DeleteWebServiceHostnameRequest" or "ConfigureWebService"
                    or "DeleteWebService" or "GetWebServiceDeletionRequest" or "RedeployWebServiceRequest"
                    or "RollbackWebServiceRequest" => new ResourceGroupDeclaration(
                        ResourceGroupDeclarationKind.ResourceByName,
                        typeof(Pole.Features.WebServices.Domain.WebService)),
                _ => new ResourceGroupDeclaration(
                    ResourceGroupDeclarationKind.Resource,
                    typeof(Pole.Features.WebServices.Domain.WebService)),
            };
            Assert.True(expected == declaration, $"{request.Name} declares {declaration}, expected {expected}.");
        }
    }

    [Fact]
    public void The_transitional_read_and_write_markers_are_gone()
    {
        Assert.Null(typeof(ITenantOperation).Assembly.GetType("Pole.Features.Core.Multitenancy.ITenantReadOperation"));
        Assert.Null(typeof(ITenantOperation).Assembly.GetType("Pole.Features.Core.Multitenancy.ITenantWriteOperation"));
        Assert.Null(
            typeof(ITenantOperation).Assembly.GetType("Pole.Features.Core.Multitenancy.ITenantCreateOperation"));
    }

    [Fact]
    public void Every_feature_set_uses_its_own_namespace_once()
    {
        Assert.Equal(
            ProductionFeatures.PermissionSets.Count,
            ProductionFeatures.PermissionSets.Select(set => set.Namespace).Distinct(StringComparer.Ordinal).Count());
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pole.slnx")))
                return directory.FullName;
        throw new InvalidOperationException("The repository root containing Pole.slnx was not found.");
    }

    /// <summary>The agreed target matrix of issue #133 for sensitive actions.</summary>
    [Theory]
    [InlineData("pole/postgres.credentials.read", TenantRole.Admin)]
    [InlineData("pole/postgres.credentials.rotate", TenantRole.Admin)]
    [InlineData("pole/seaweedfs.credentials.read", TenantRole.Admin)]
    [InlineData("pole/seaweedfs.credentials.rotate", TenantRole.Admin)]
    [InlineData("pole/secrets.managed-bindings.write", TenantRole.Admin)]
    [InlineData("pole/web-services.deployment-tokens.manage", TenantRole.Admin)]
    [InlineData("pole/gitops.manage", TenantRole.Admin)]
    [InlineData("pole/git-providers.manage", TenantRole.Admin)]
    [InlineData("pole/backups.restore", TenantRole.Admin)]
    [InlineData("pole/backups.archives.forget", TenantRole.Admin)]
    [InlineData("pole/private-access.grants.manage", TenantRole.Admin)]
    [InlineData("pole/audit.tenant.read", TenantRole.Admin)]
    [InlineData("pole/tenants.members.manage", TenantRole.Admin)]
    [InlineData("pole/tenants.owners.manage", TenantRole.Owner)]
    [InlineData("pole/web-services.write", TenantRole.Member)]
    [InlineData("pole/web-services.delete", TenantRole.Member)]
    [InlineData("pole/web-services.read", TenantRole.Viewer)]
    public void Sensitive_permissions_belong_to_their_target_roles(string permission, TenantRole minimum)
    {
        Assert.True(Catalog.Contains(permission), $"'{permission}' is not declared.");
        foreach (var role in Enum.GetValues<TenantRole>())
            Assert.Equal(role >= minimum, Catalog.Grants(role, permission));
    }
}
