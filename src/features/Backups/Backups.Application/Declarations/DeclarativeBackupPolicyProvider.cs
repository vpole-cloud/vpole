// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Backups.Application.Commands;
using Pole.Features.Backups.Application.Configuration;
using Pole.Features.Backups.Application.Mongo;
using Pole.Features.Backups.Contracts;
using Pole.Features.Backups.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Mediator;
using Pole.Scheduling;
using Pole.Workloads;
using ConfigureBackupPolicy = Pole.Features.Backups.Application.Commands.ConfigureBackupPolicy;

namespace Pole.Features.Backups.Application.Declarations;

internal sealed record BackupPolicyDeclaration(
    ResourceAddress Service,
    string Destination,
    string Schedule,
    bool Suspended,
    int RetentionDays
);

internal sealed class DeclarativeBackupPolicyProvider(
    IMongoCollection<BackupPolicy> policies,
    IMongoCollection<BackupDestination> destinations,
    IGitOpsMutations git,
    IGitOperationCommands commands,
    IMediator mediator,
    MongoRunTransaction transactions,
    IEnumerable<IBackupProvider> services,
    LoadResourceRegistrationPlanningSnapshot loadRegistration,
    FenceResourceRegistrationPlanningSnapshot fenceRegistration,
    LoadResourceDeploymentPlanningSnapshot loadPlacements,
    FenceResourceDeploymentPlanningSnapshot fencePlacements
) : BackupDeclarationProvider<BackupPolicy, BackupPolicyInput>(policies, git, commands, mediator, transactions),
    IDeclarativeLifecycleWarningProvider
{
    /// <summary>The changed field of a policy that moves to another destination.</summary>
    private const string DestinationField = "configuration.destinationId";

    private readonly IReadOnlyDictionary<string, IBackupProvider> providers = services.ToDictionary(
        s => s.DeclarationKind,
        StringComparer.Ordinal);

    public override string Kind => BackupDeclarationKinds.Policy;
    protected override GitLifecycleProtection Protection => GitLifecycleProtection.ConfigurationOnly;

    protected override UpdateDefinition<BackupPolicy> PlanningFence =>
        Builders<BackupPolicy>.Update.Inc(p => p.PlanningFence, 1);

    protected override bool Deleting(BackupPolicy policy) => policy.Deleting;

    public override JsonElement NormalizeAndValidate(JsonElement spec)
    {
        var value = DeclarationJson.Read<BackupPolicyDeclaration>(spec);
        DeclarationJson.Require(
            value.Service is not null && DeclarationNames.Valid(value.Service.Name) && value.Service.Kind is not null &&
            providers.ContainsKey(value.Service.Kind),
            "spec.service");
        DeclarationJson.Require(DeclarationNames.Valid(value.Destination), "spec.destination");
        DeclarationJson.Require(
            value.Schedule is { Length: <= 120 } && UtcCronSchedule.TryParse(value.Schedule, out _),
            "spec.schedule");
        var cron = UtcCronSchedule.Parse(value.Schedule).Expression;
        DeclarationJson.Require(
            providers[value.Service.Kind].ValidateSchedule(new(cron, value.Suspended, value.RetentionDays)) is
                BackupScheduleAccepted,
            "spec.retentionDays");
        return DeclarationJson.Write(value with { Schedule = cron });
    }

    public override DeclarationFacts Facts(JsonElement spec)
    {
        var value = DeclarationJson.Read<BackupPolicyDeclaration>(spec);
        return new(
            null,
            [],
            [
                new(value.Service, "spec.service"),
                new(new(BackupDeclarationKinds.Destination, value.Destination), "spec.destination")
            ],
            [new("ServiceBackupPolicy", value.Service, value.Service)],
            []);
    }

    public override IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec) =>
    [
        new(
            DeclarationPhase.Configure,
            Facts(spec)
                .References
                .Select(r => new DeclarationDependency(r.Target, DeclarationPhase.Configure))
                .ToArray())
    ];

    protected override DeclarationProjection Project(BackupPolicy entity) => Project(
        new(
            entity.Name,
            entity.ResourceType,
            entity.ResourceId,
            entity.DestinationId,
            entity.Schedule,
            entity.Suspended,
            entity.RetentionDays));

    private static DeclarationProjection Project(BackupPolicyInput policy) => new(
        DeclarationJson.Write(new { policy.ResourceType, policy.ResourceId }),
        DeclarationJson.Write(new { policy.DestinationId, policy.Schedule, policy.Suspended, policy.RetentionDays }));

    protected override async Task<ResolveBackupDeclarationOutcome<BackupPolicyInput>> ResolveAsync(
        BackupDeclarationRead read,
        bool fence)
    {
        var spec = DeclarationJson.Read<BackupPolicyDeclaration>(read.Declaration.Spec);
        var resourceId = await read.ResolveAsync(spec.Service);
        var destinationId = await read.ResolveAsync(new(BackupDeclarationKinds.Destination, spec.Destination));
        if (resourceId is null || destinationId is null || !providers.TryGetValue(spec.Service.Kind, out var provider))
            return new BackupDeclarationReferenceUnavailable();
        var type = ResourceTypeId.Create(provider.ResourceType);
        var input = new BackupPolicyInput(
            read.Declaration.Address.Name,
            type.Value,
            resourceId,
            destinationId,
            spec.Schedule,
            spec.Suspended,
            spec.RetentionDays);
        // The run creates the destination before it changes the policy, and only then its group and scope can be checked.
        if (read.IsPlanned(new(BackupDeclarationKinds.Destination, spec.Destination)))
            return read.Adopts
                ? new BackupDeclarationDestinationNotCreated()
                : new ResolvedBackupDeclaration<BackupPolicyInput>(input, Project(input));

        var destination = await destinations
            .Find(read.Session, BackupsFilters<BackupDestination>.ById(read.TenantId, destinationId))
            .SingleOrDefaultAsync(read.CancellationToken);
        var registration = await loadRegistration(
            new(read.TenantId, type, resourceId),
            read.Session,
            read.CancellationToken);
        if (destination is null || registration is null)
            return new BackupDeclarationReferenceUnavailable();
        if (registration.Resource.ResourceGroupId != destination.ResourceGroupId)
            return new BackupDeclarationDestinationElsewhere();
        if (await loadPlacements(new(read.TenantId, type, resourceId), read.Session, read.CancellationToken) is not
            ResourceDeploymentPlanningSnapshot { Items.Count: 1 } placements)
            return new BackupDeclarationReferenceUnavailable();
        var placement = placements.Items[0];
        if (placement.State != ResourceDeploymentPlanningState.Active)
            return new BackupDeclarationReferenceUnavailable();
        if (placement.IsolationScopeId != destination.IsolationScopeId)
            return new BackupDeclarationDestinationElsewhere();
        if (fence)
        {
            var write = await destinations.UpdateOneAsync(
                read.Session,
                BackupConfigurationFilters<BackupDestination>.AtRevision(
                    read.TenantId,
                    destinationId,
                    destination.Revision),
                Builders<BackupDestination>.Update.Inc(d => d.ReferenceFence, 1),
                cancellationToken: read.CancellationToken);
            if (write.ModifiedCount != 1 ||
                await fenceRegistration(registration, read.Session, read.CancellationToken) is not
                    ResourceRegistrationSnapshotFenced ||
                await fencePlacements(placements, read.Session, read.CancellationToken) is not
                    ResourceDeploymentPlanningFenced)
                return new BackupDeclarationReferenceUnavailable();
        }

        return new ResolvedBackupDeclaration<BackupPolicyInput>(
            input,
            Project(input) with
            {
                Dependencies = new(
                [
                    new(
                        DeclarationVersionKeys.Resource(BackupDeclarationKinds.Destination, destinationId),
                        destination.Revision),
                    new(
                        ResourceGroupVersionKeys.RegistrationReferenceFence(registration.Resource.RegistrationId),
                        registration.ReferenceFence),
                    new(
                        ResourceDeploymentVersionKeys.DesiredGeneration(placement.DeploymentId),
                        placement.DesiredGeneration),
                    new(
                        ResourceDeploymentVersionKeys.ResourceRevision(placement.DeploymentId),
                        placement.ResourceRevision)
                ])
            });
    }

    protected override BackupDeclarationCommand Command(
        GitOperation operation,
        BackupPolicyInput input,
        BackupPolicy? current)
    {
        var spec = DeclarationJson.Read<BackupPolicyDeclaration>(operation.Declaration.Spec);
        if (current is null)
            return new CreateBackupPolicy(
                operation.Context.TenantId,
                input.Name,
                new ResourceReference(spec.Service.Kind, spec.Service.Name),
                spec.Destination,
                spec.Schedule,
                spec.RetentionDays,
                spec.Suspended,
                new AcceptedBackupPolicyCreation(
                    operation.ResourceId,
                    new AuthorizedResource(input.ResourceType, input.ResourceId),
                    input.DestinationId));

        // The command does not name the database of a policy that exists.
        return current.ResourceType == input.ResourceType && current.ResourceId == input.ResourceId
            ? new ConfigureBackupPolicy(
                operation.Context.TenantId,
                input.Name,
                spec.Destination,
                spec.Schedule,
                spec.RetentionDays,
                spec.Suspended,
                Accepted: new AcceptedBackupPolicy(operation.ResourceId, input.DestinationId))
            : new BackupDeclarationPolicyIdentityImmutable();
    }

    protected override IMediatorRequest<BackupCommandOutcome> Removal(BackupPolicy current) => new DeleteBackupPolicy(
        current.TenantId,
        current.Name,
        Accepted: new AcceptedBackupVersion(current.Id, current.Revision));

    /// <summary>The policy still waits for its running copies.</summary>
    protected override RemoveLifecycleResourceOutcome Removed => new GitLifecycleRemovalRequested();

    /// <summary>
    ///     What a reader of the plan cannot see from the changed fields: the backups of a database end, or old copies stay
    ///     without retention after a move to another destination.
    /// </summary>
    public Task<IReadOnlyList<string>> ReadLifecycleWarningsAsync(
        ReadLifecycleWarningsRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(
        request.Action switch
        {
            GitLifecycleAction.Remove or GitLifecycleAction.Replace => [BackupPlanWarnings.BackupsStop],
            GitLifecycleAction.Apply or GitLifecycleAction.Adopt when request.ChangedFields.Contains(DestinationField)
                => [BackupPlanWarnings.CopiesStayAfterMove, BackupPlanWarnings.NextCopyWaitsForSchedule],
            _ => [],
        });
}

/// <summary>Stable codes of the plan warnings about backups. They never name a resource.</summary>
internal static class BackupPlanWarnings
{
    public const string BackupsStop = "BackupsStop";
    public const string CopiesStayAfterMove = "BackupCopiesStayAfterMove";
    public const string NextCopyWaitsForSchedule = "BackupWaitsForSchedule";
}
