// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Features.Audit.Domain;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Application.Declarations;
using Pole.Features.Functions.Application.Endpoints;
using Pole.Features.Functions.Domain;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceDeployments.Domain;
using Pole.Features.Secrets.Contracts;
using Pole.Features.Secrets.Domain;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

[Collection(IntegrationTestCollection.Tenant2)]
public sealed class FunctionDriftTests(
    MongoReplicaSetFixture fixture
) : DeclarativePipelineTestBase(fixture)
{
    [Fact]
    public async Task FunctionSameShaRepairsManagedFieldsThenNoOpsWithoutNewRevisionOrTriggerIdentity()
    {
        await SeedFunctionPlanningCatalog();
        var files = FunctionSnapshot();
        var initial = await Apply(files);
        Assert.True(initial.Snapshot.Valid, JsonSerializer.Serialize(initial.Snapshot.Diagnostics));
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, initial.Status);
        var original = await CurrentFunction();
        var first = await FunctionRevisions.Find(item => item.Id == original.PendingRevisionId).SingleAsync();
        Assert.Equal(2, original.NextRevisionNumber);
        Assert.All(first.Spec.Handlers, handler => Assert.NotEmpty(handler.Trigger.TriggerId));
        var placement = await DbContext.ResourceDeployments.Find(item => item.ResourceId == original.Id).SingleAsync();
        var scope = await DbContext.IsolationScopes
            .Find(item => item.TenantId == Data.TenantId && item.Name == "function-scope")
            .SingleAsync();
        Assert.Equal(scope.Id, placement.IsolationScopeId);
        Assert.Equal(first.Spec.Resources.Requests.CpuMillis, placement.ResolvedPlacement.Compute.Requests.CpuMillis);
        await FunctionRevisions.UpdateOneAsync(
            item => item.Id == first.Id,
            Builders<FunctionRevision>.Update.Set(
                item => item.Spec.Image,
                first.Spec.Image with
                {
                    Digest = "sha256:server-owned", PullSecretName = "server-owned-credential",
                }));
        await FailFunctionRuntime(original);
        var failed = await CurrentFunction();
        Assert.Null(failed.ActiveRevisionId);
        Assert.Null(failed.PendingRevisionId);
        var events = await BusinessEvents();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        Assert.Equal(events, await BusinessEvents());
        Assert.Equal(2, (await CurrentFunction()).NextRevisionNumber);

        await FunctionApps.UpdateOneAsync(
            item => item.Id == original.Id,
            Builders<FunctionApp>.Update
                .Set(item => item.Tags, ImmutableHashSet.Create("private-drift"))
                .Inc(item => item.PlanningFence, 1));
        await DbContext.ResourceDeployments.UpdateOneAsync(
            item => item.Id == placement.Id,
            Builders<ResourceDeployment>.Update
                .Set(
                    item => item.ResolvedPlacement.Compute.Limits,
                    placement.ResolvedPlacement.Compute.Limits with { CpuMillis = 9999 })
                .Inc(item => item.Revision, 1));
        var downloads = repository.ReadCommits.Count;
        var repaired = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, repaired.Status);
        Assert.Equal(downloads, repository.ReadCommits.Count);
        var current = await CurrentFunction();
        Assert.Equal(3, current.NextRevisionNumber);
        Assert.True(original.Tags.SetEquals(current.Tags));
        var second = await FunctionRevisions.Find(item => item.Id == current.PendingRevisionId).SingleAsync();
        Assert.Equal("sha256:server-owned", second.Spec.Image.Digest);
        Assert.Equal("server-owned-credential", second.Spec.Image.PullSecretName);
        Assert.Equal(
            first.Spec.Handlers.Select(handler => handler.Trigger.TriggerId),
            second.Spec.Handlers.Select(handler => handler.Trigger.TriggerId));
        Assert.Equal(
            1,
            Assert.IsType<TimerFunctionTriggerSpec>(
                    second.Spec.Handlers.Single(handler => handler.Name == "clock").Trigger)
                .ScheduleVersion);
        var operations = (await Services.GetRequiredService<GitRepositoryQueries>()
            .OperationsAsync(Data.TenantId, source, repaired.Context!.RunId, 1, 20, default))!.Items;
        Assert.DoesNotContain("private-drift", JsonSerializer.Serialize(operations));
        var configure = operations
            .Single(item => item.Kind == "FunctionApp" && item.Phase == DeclarationPhase.Configure)
            .Plan!;
        Assert.Equal(GitPlannedAction.Update, configure.Action);
        Assert.Contains("configuration.tags", configure.ChangedFields);
        events = await BusinessEvents();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var stable = await CurrentFunction();
        Assert.Equal(current.NextRevisionNumber, stable.NextRevisionNumber);
        Assert.Equal(current.UpdatedAtUtc, stable.UpdatedAtUtc);
        Assert.Equal(events, await BusinessEvents());
        Assert.Equal(
            2,
            await FunctionRevisions.CountDocumentsAsync(
                Builders<FunctionRevision>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        var detail = await ActivatorUtilities.CreateInstance<GetFunctionAppByIdHandler>(Services)
            .HandleAsync(new GetFunctionAppByIdRequest(original.Id, original.TenantId));
        Assert.NotNull(Assert.IsType<FunctionAppDetailsDto>(detail.Value).FunctionApp.GitOps);
        var manualSpec = new FunctionRevisionRequest(
            new FunctionImageRequest("example.test", "function", "manual"),
            second.Spec.Configuration,
            second.Spec.Resources,
            second.Spec.Scaling,
            [
                new FunctionHandlerRequest(
                    "hello",
                    10,
                    new HttpFunctionTriggerRequest("hello", ["GET"], FunctionExposure.Internal)),
            ]);
        var updated = await ActivatorUtilities.CreateInstance<UpdateFunctionAppHandler>(Services)
            .HandleAsync(
                new UpdateFunctionAppRequest(
                    original.Id,
                    new UpdateFunctionAppRequestBody(manualSpec, ["manual"]),
                    original.TenantId,
                    Data.User));
        Assert.IsType<FunctionAppGitOwnedConfiguration>(Assert.IsType<UpdateFunctionAppError>(updated.Value).Value);
        var deleted = await ActivatorUtilities.CreateInstance<DeleteFunctionAppHandler>(Services)
            .HandleAsync(new DeleteFunctionAppRequest(original.Id, original.TenantId, Data.User));
        Assert.IsType<FunctionAppGitOwnedConfiguration>(Assert.IsType<DeleteFunctionAppError>(deleted.Value).Value);

        // Prepare, the first configuration and the repair each record once; no-op runs and the rejected manual
        // changes record nothing, and the drifted tag value never reaches a record.
        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, original.Id);
        Assert.Equal(
            ["pole/function-app.created", "pole/function-app.updated", "pole/function-app.updated"],
            records.Select(record => record.ActionId));
        Assert.Equal(
            [initial.Context!.RunId, initial.Context.RunId, repaired.Context.RunId],
            records.Select(record => Assert.IsType<AutomationAuditActorRecord>(record.Actor).RunId));
        Assert.All(
            records,
            record => Assert.Equal(
                ("pole/gitops-source", source),
                (((AutomationAuditActorRecord)record.Actor).SourceType,
                    ((AutomationAuditActorRecord)record.Actor).SourceId)));
        Assert.Equal(["computeProfile"], records[0].Changes.Select(change => change.Field));
        Assert.Contains(records[1].Changes, change => change.Field == "image.tag" && change.Values!.Before is null);
        Assert.Equal(["tags"], records[2].Changes.Select(change => change.Field));
        Assert.DoesNotContain(
            "private-drift",
            string.Join('\n', records.Select(record => record.ToBsonDocument().ToJson())),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task FunctionMissingSecretKeepsPreparedInertThenResumesAndRotationIsNoOp()
    {
        await SeedFunctionPlanningCatalog();
        var files = FunctionSnapshot(secrets: true);
        var blocked = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.Blocked, blocked.Status);
        Assert.Contains(
            blocked.Operations,
            item => item.Failure is FunctionDeclarationSecretRejected
            {
                Reason: ConsumerSecretReferenceError.SecretValuesMissing,
            });
        var prepared = await CurrentFunction();
        Assert.Equal(FunctionAppDesiredState.Prepared, prepared.DesiredState);
        Assert.Equal(1, prepared.NextRevisionNumber);
        Assert.Equal(
            0,
            await FunctionRevisions.CountDocumentsAsync(
                Builders<FunctionRevision>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        Assert.Empty((await FunctionRoutes.Find(item => item.FunctionAppId == prepared.Id).SingleAsync()).HttpRoutes);
        Assert.IsType<PreparedResourceDeploymentState>(
            (await DbContext.ResourceDeployments.Find(item => item.ResourceId == prepared.Id).SingleAsync()).State);
        await Supply("not-exposed-to-gitops");
        var resumed = await Pipeline.ResumeAsync(blocked.Context!);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, resumed.Status);
        var app = await CurrentFunction();
        Assert.Equal(prepared.Id, app.Id);
        Assert.Equal(FunctionAppDesiredState.Enabled, app.DesiredState);
        Assert.Equal(2, app.NextRevisionNumber);
        var secret = await Secrets.Find(Builders<Secret>.Filter.Eq(item => item.TenantId, Data.TenantId)).SingleAsync();
        var revision = await FunctionRevisions.Find(item => item.Id == app.PendingRevisionId).SingleAsync();
        Assert.Equal(secret.Id, revision.Spec.Configuration.SecretReferences["STAGE_FIVE_SECRET"].SecretId);
        await Supply("rotated-private-value");
        var events = await BusinessEvents();
        var stable = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, stable.Status);
        Assert.Equal(events, await BusinessEvents());
        Assert.Equal(2, (await CurrentFunction()).NextRevisionNumber);
        var view = await Services.GetRequiredService<GitRepositoryQueries>()
            .RunAsync(Data.TenantId, source, stable.Context!.RunId, default);
        Assert.DoesNotContain("rotated-private-value", JsonSerializer.Serialize(view));
        var records = await Fixture.Database.AuditRecordsForAsync(Data.TenantId, secret.Id);
        Assert.Equal(
            ["pole/secret.created", "pole/secret.bound", "pole/secret.rotated", "pole/secret.rotated"],
            records.Select(record => record.ActionId));
        var bound = records[1];
        Assert.Equal("pole/gitops-source", Assert.IsType<AutomationAuditActorRecord>(bound.Actor).SourceType);
        Assert.Equal(
            new AuditSubjectRecord("pole/function-app", app.Id, app.Name, app.ResourceGroupId, null),
            bound.Subjects[1]);
        Assert.Empty(bound.Changes);
    }

    [Theory]
    [InlineData("route")]
    [InlineData("scope")]
    public async Task FunctionImmutableIdentityChangesBlockWithoutNewRevisions(string field)
    {
        await SeedFunctionPlanningCatalog();
        await Apply(FunctionSnapshot());
        var original = await CurrentFunction();
        var events = await BusinessEvents();
        var changed = field == "route" ? FunctionSnapshot(route: "other-route") : FunctionSnapshot(scope: null);
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(changed)).Status);
        Assert.Equal(original.NextRevisionNumber, (await CurrentFunction()).NextRevisionNumber);
        Assert.Equal(events, await BusinessEvents());
    }

    [Fact]
    public async Task FunctionMissingCreatedIdentityAndMissingLatestRevisionAreNeverRecreated()
    {
        await SeedFunctionPlanningCatalog();
        var files = FunctionSnapshot();
        await Apply(files);
        var app = await CurrentFunction();
        await FunctionRevisions.DeleteOneAsync(item => item.Id == app.PendingRevisionId);
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(files)).Status);
        Assert.Equal(
            0,
            await FunctionRevisions.CountDocumentsAsync(
                Builders<FunctionRevision>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        await FunctionApps.DeleteOneAsync(item => item.Id == app.Id);
        Assert.Equal(RepositoryPipelineStatus.Blocked, (await Apply(files)).Status);
        Assert.Equal(
            0,
            await FunctionApps.CountDocumentsAsync(
                Builders<FunctionApp>.Filter.Eq(item => item.TenantId, Data.TenantId)));
    }

    [Fact]
    public async Task FunctionNoOpReplansWhenManagedConfigurationChangesAfterPlanning()
    {
        await SeedFunctionPlanningCatalog();
        var files = FunctionSnapshot();
        await Apply(files);
        await FailFunctionRuntime(await CurrentFunction());
        var intercepted = false;
        var mutations = new BeforeNoOp(
            Services.GetRequiredService<IGitOpsMutations>(),
            async (operation, ct) =>
            {
                if (intercepted || operation.Declaration.Address.Kind != "FunctionApp" ||
                    operation.Phase != DeclarationPhase.Configure)
                    return;

                intercepted = true;
                var app = await CurrentFunction();
                await FunctionApps.UpdateOneAsync(
                    item => item.Id == app.Id,
                    Builders<FunctionApp>.Update.Set(item => item.Tags, ImmutableHashSet.Create("racing-change")),
                    cancellationToken: ct);
            });
        var result = await new RepositoryPipelineDriver(Services, Fixture, Data, repository, customMutations: mutations)
            .SubmitAsync(new GitSourceIdentity(Data.TenantId, source), files);
        Assert.True(intercepted);
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.True((await CurrentFunction()).Tags.SetEquals(["functions"]));
        Assert.Equal(3, (await CurrentFunction()).NextRevisionNumber);
    }

    [Fact]
    public async Task FunctionInternetAccessComesFromTheDeclaration()
    {
        await SeedFunctionPlanningCatalog();
        var files = FunctionSnapshot();
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);
        var closed = await CurrentFunction();
        Assert.False(
            (await FunctionRevisions.Find(item => item.Id == closed.PendingRevisionId).SingleAsync()).Spec
            .InternetAccess);
        await FailFunctionRuntime(closed);

        files[1] = files[1] with
        {
            Content = files[1]
                .Content
                .Replace(
                    $"functionRoute: function-worker-{Data.TenantId}",
                    $"internetAccess: true\n  functionRoute: function-worker-{Data.TenantId}"),
        };
        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, (await Apply(files)).Status);

        var opened = await CurrentFunction();
        Assert.True(
            (await FunctionRevisions.Find(item => item.Id == opened.PendingRevisionId).SingleAsync()).Spec
            .InternetAccess);
    }

    [Theory]
    [InlineData("unknown-root")]
    [InlineData("trigger-identity")]
    [InlineData("invalid-resources")]
    [InlineData("reserved-route")]
    [InlineData("reserved-environment")]
    [InlineData("missing-exposure")]
    [InlineData("missing-trigger-type")]
    public async Task FunctionInvalidSchemaRejectsWholeSnapshotBeforeMutations(string invalid)
    {
        await SeedFunctionPlanningCatalog();
        var files = FunctionSnapshot();
        var content = files[1].Content;
        content = invalid switch
        {
            "unknown-root" => content.Replace(
                $"functionRoute: function-worker-{Data.TenantId}",
                $"unknown: true\n  functionRoute: function-worker-{Data.TenantId}"),
            "trigger-identity" => content.Replace(
                "exposure: Internal, type: http",
                "exposure: Internal, triggerId: client-selected, type: http"),
            "invalid-resources" => content.Replace("cpuMillis: 500", "cpuMillis: 0"),
            "reserved-route" => content.Replace(
                $"functionRoute: function-worker-{Data.TenantId}",
                "functionRoute: api"),
            "reserved-environment" => content.Replace("APP_MODE: production", "PoleFunctions__TenantId: unsafe"),
            "missing-exposure" => content.Replace("exposure: Internal, ", ""),
            "missing-trigger-type" => content.Replace(", type: http", ""),
            _ => throw new ArgumentOutOfRangeException(nameof(invalid)),
        };
        files[1] = files[1] with { Content = content };
        var result = await Apply(files);
        Assert.Equal(RepositoryPipelineStatus.InvalidSnapshot, result.Status);
        Assert.Equal(
            0,
            await FunctionApps.CountDocumentsAsync(
                Builders<FunctionApp>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        Assert.Equal(
            0,
            await Inventory.CountDocumentsAsync(
                Builders<ManagedDeclaration>.Filter.Eq(item => item.TenantId, Data.TenantId)));
    }

    [Fact]
    public async Task FunctionConfigureRollsBackRevisionPlacementOwnershipAndEventsThenRecovers()
    {
        await SeedFunctionPlanningCatalog();
        var called = false;
        var original = Services.GetRequiredService<RequestResourceDeploymentSetApply>();
        RequestResourceDeploymentSetApply rejectAfterApply = async (
            request, session,
            ct) =>
        {
            var result = await original(request, session, ct);
            Assert.IsType<MutatedResourceDeployments>(result.Value);
            var app = await FunctionApps.Find(session, item => item.Id == request.ResourceId).SingleAsync(ct);
            Assert.NotNull(app.PendingRevisionId);
            Assert.Equal(
                1,
                await FunctionRevisions.CountDocumentsAsync(
                    session,
                    item => item.FunctionAppId == app.Id,
                    cancellationToken: ct));
            called = true;
            return new ResourceDeploymentMutationError(
                new ResourceDeploymentPlacementUnavailable(request.ResourceId, app.Placement.ResourceDeploymentId));
        };
        var providers = Services.GetServices<IDeclarativeResourceProvider>().ToArray();
        var provider = providers.Single(item => item.Kind == "FunctionApp");
        var executionType = provider.GetType()
            .Assembly
            .GetType(
                "Pole.Features.Functions.Application.Declarations.FunctionDeclarationExecution",
                throwOnError: true)!;
        var execution = ActivatorUtilities.CreateInstance(Services, executionType, rejectAfterApply);
        var failing = (IDeclarativeResourceProvider)ActivatorUtilities.CreateInstance(
            Services,
            provider.GetType(),
            execution);
        var registry = new DeclarativeProviderRegistry(
            providers.Select(item => item.Kind == "FunctionApp" ? failing : item));
        var result = await new RepositoryPipelineDriver(Services, Fixture, Data, repository, customProviders: registry)
            .SubmitAsync(new GitSourceIdentity(Data.TenantId, source), FunctionSnapshot());
        Assert.True(called);
        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        var prepared = await CurrentFunction();
        Assert.Equal(FunctionAppDesiredState.Prepared, prepared.DesiredState);
        Assert.Equal(1, prepared.NextRevisionNumber);
        Assert.Null(prepared.PendingRevisionId);
        Assert.Equal(
            0,
            await FunctionRevisions.CountDocumentsAsync(
                Builders<FunctionRevision>.Filter.Eq(item => item.TenantId, Data.TenantId)));
        Assert.IsType<PreparedResourceDeploymentState>(
            (await DbContext.ResourceDeployments.Find(item => item.ResourceId == prepared.Id).SingleAsync()).State);
        var inventory = await Inventory.Find(item => item.TenantId == Data.TenantId && item.Kind == "FunctionApp")
            .SingleAsync();
        Assert.Null(inventory.Projections.Applied);
        var events = await DbContext.OutboxMessages
            .Find(item => item.TenantId == Data.TenantId && item.EventType.StartsWith("pole.functions/"))
            .ToListAsync();
        Assert.Empty(events);
        Assert.Equal(
            ["pole/function-app.created"],
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, prepared.Id))
            .Select(record => record.ActionId));
        Assert.Equal(
            RepositoryPipelineStatus.ConfigurationApplied,
            (await Pipeline.ResumeAsync(result.Context!)).Status);
        Assert.Equal(
            ["pole/function-app.created", "pole/function-app.updated"],
            (await Fixture.Database.AuditRecordsForAsync(Data.TenantId, prepared.Id))
            .Select(record => record.ActionId));
        Assert.Equal(2, (await CurrentFunction()).NextRevisionNumber);
        Assert.Equal(
            1,
            await FunctionRevisions.CountDocumentsAsync(
                Builders<FunctionRevision>.Filter.Eq(item => item.TenantId, Data.TenantId)));
    }
}
