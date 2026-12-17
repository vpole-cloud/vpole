// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Database;
using Pole.Features.GitProviders.Contracts;
using Pole.Features.SourceBuilds.Application.Common;
using Pole.Features.SourceBuilds.Application.Mongo;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.SourceBuilds.Domain;

namespace Pole.Features.SourceBuilds.Application.Configurations;

/// <summary>
///     A configuration to create. Persistence builds it once the WebService's admission, in the same transaction, names
///     the group the configuration belongs to.
/// </summary>
public sealed record CreateSourceBuildConfigurationCommand(
    NewSourceBuildConfiguration Configuration,
    long RepositoryRevision,
    AuditActor Actor
);

/// <summary>Everything a new configuration needs except its group, which comes from its WebService.</summary>
public sealed record NewSourceBuildConfiguration(
    string Id,
    string TenantId,
    string TechnicalName,
    string SourceRepositoryId,
    string WebServiceId,
    SourceBuildRecipe Recipe,
    SourceBuildConfigurationOrigin Origin,
    DateTime CreatedAtUtc
)
{
    public SourceBuildConfiguration InGroup(string resourceGroupId) => SourceBuildConfigurationFactory.Create(
        TenantId,
        resourceGroupId,
        TechnicalName,
        SourceRepositoryId,
        WebServiceId,
        Recipe,
        Origin,
        new SourceBuildConfigurationFactory.CreateOptions(Id, CreatedAtUtc));
}

public union PersistCreatedSourceBuildConfigurationOutcome(
    SourceBuildConfiguration,
    SourceBuildConfigurationAlreadyExists,
    SourceBuildConfigurationWebServiceNotFound,
    SourceBuildConfigurationNameConflict,
    SourceBuildConfigurationRepositoryChanged);

public delegate Task<PersistCreatedSourceBuildConfigurationOutcome> CreateSourceBuildConfiguration(
    CreateSourceBuildConfigurationCommand command,
    CancellationToken cancellationToken = default);

internal sealed class MongoCreateSourceBuildConfiguration(
    IMongoCollection<SourceBuildConfiguration> configurations,
    MongoRunTransaction transactions,
    FenceSourceRepository fenceRepository,
    AdmitSourceBuildWebService admitWebService,
    StoreOutboxWrites outbox,
    AppendTenantAuditRecord appendAuditRecord
)
{
    public Task<PersistCreatedSourceBuildConfigurationOutcome> InvokeAsync(
        CreateSourceBuildConfigurationCommand command,
        CancellationToken cancellationToken = default) =>
        transactions.InvokeOutcomeAsync<PersistCreatedSourceBuildConfigurationOutcome>(
            async (transaction, ct) =>
            {
                var result = await InsertAsync(command, transaction.Session, ct);
                return result is SourceBuildConfiguration ? transaction.Commit(result) : transaction.Abort(result);
            },
            cancellationToken);

    public async Task<PersistCreatedSourceBuildConfigurationOutcome> InsertAsync(
        CreateSourceBuildConfigurationCommand command,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var proposed = command.Configuration;
        if (await fenceRepository(
                new FenceSourceRepositoryRequest(
                    proposed.TenantId,
                    proposed.SourceRepositoryId,
                    command.RepositoryRevision),
                session,
                cancellationToken) is not SourceRepositoryFenced)
            return new SourceBuildConfigurationRepositoryChanged(proposed.SourceRepositoryId);

        if (await configurations.Find(
                    session,
                    SourceBuildConfigurationFilters.ByName(proposed.TenantId, proposed.TechnicalName))
                .AnyAsync(cancellationToken))
            return new SourceBuildConfigurationNameConflict(proposed.TechnicalName);

        if (await configurations.Find(
                    session,
                    SourceBuildConfigurationFilters.ByWebService(proposed.TenantId, proposed.WebServiceId))
                .AnyAsync(cancellationToken))
            return new SourceBuildConfigurationAlreadyExists(proposed.WebServiceId);

        if (await admitWebService(
                new AdmitSourceBuildWebServiceRequest(
                    proposed.TenantId,
                    proposed.WebServiceId,
                    proposed.Id,
                    SourceBuildAdmissionPurpose.Configure),
                session,
                cancellationToken) is not SourceBuildWebServiceAdmitted admitted)
            return new SourceBuildConfigurationWebServiceNotFound(proposed.WebServiceId);

        // The configuration belongs to its WebService's group for good, also after the WebService is deleted.
        var configuration = proposed.InGroup(admitted.ResourceGroupId);

        try
        {
            await configurations.InsertOneAsync(session, configuration, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                        exception,
                                                        SourceBuildIndexes.TenantName,
                                                        configurations.CollectionNamespace.CollectionName))
        {
            return new SourceBuildConfigurationNameConflict(configuration.TechnicalName);
        }
        catch (MongoWriteException exception) when (MongoDuplicateKey.IsForIndex(
                                                        exception,
                                                        SourceBuildIndexes.TenantWebService,
                                                        configurations.CollectionNamespace.CollectionName))
        {
            return new SourceBuildConfigurationAlreadyExists(configuration.WebServiceId);
        }

        await outbox(session, [OutboxWrite.Create(configuration.ToChangedEvent())], cancellationToken);
        await appendAuditRecord(
            SourceBuildAudit.CreatedRecord(configuration, command.Actor),
            session,
            cancellationToken);
        return configuration;
    }
}
