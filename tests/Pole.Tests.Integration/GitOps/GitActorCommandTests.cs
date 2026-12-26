// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Database;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Mediator;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>
///     A provider that changes its resource only through Mediator commands, run by the real worker with the production
///     authorization behavior.
/// </summary>
[Collection(IntegrationTestCollection.Tenant2)]
public sealed class GitActorCommandTests(
    MongoReplicaSetFixture fixture
) : MediatorIntegrationTestBase(fixture)
{
    private readonly GadgetBehavior behavior = new();
    private readonly TestRepositorySnapshots repository = new();
    private readonly string source = ObjectId.GenerateNewId().ToString();

    private RepositoryPipelineDriver Pipeline => new(Services, Fixture, Data, repository);
    private GitSourceIdentity Identity => new(Data.TenantId, source);

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.Remove(services.Single(item => item.ImplementationType == typeof(FakeAuthBehaviour<,>)));
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(TenantAuthorizationBehavior<,>));
        services.AddSingleton<IRepositorySnapshotProvider>(repository);
        services.AddSingleton(behavior);
        services.AddSingleton(Fixture.Database.GetCollection<TestGadget>("TestGadgets"));
        services.AddSingleton(GadgetAudit.Actions);
        services.AddScoped<IDeclarativeResourceProvider, GadgetProvider>();
        services.AddScoped<IMediatorOutcomeHandler<SetGadget, GadgetOutcome>, SetGadgetHandler>();
        services.AddScoped<IMediatorOutcomeHandler<RemoveGadget, GadgetOutcome>, RemoveGadgetHandler>();
    }

    [Fact]
    public async Task ACommandCommitsTheResourceReceiptAndAuditRecordTogether()
    {
        var result = await ApplyAsync();

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.True(Assert.Single(result.Operations).Changed);
        var gadget = Assert.Single(await GadgetsAsync());
        Assert.Equal((1, 1L), (gadget.Value, gadget.Revision));
        var receipt = Assert.Single(await ReceiptsAsync());
        Assert.Null(receipt.Blocker);
        Assert.True(receipt.Changed);
        Assert.Equal(gadget.Id, receipt.ResourceId);
        var record = Assert.Single(await AuditAsync());
        Assert.Equal(GadgetAudit.Changed, record.ActionId);
        var actor = Assert.IsType<AutomationAuditActorRecord>(record.Actor);
        Assert.Equal((AuditSourceTypes.GitOps, source, receipt.RunId), (actor.SourceType, actor.SourceId, actor.RunId));
    }

    [Fact]
    public async Task AnOperationThatAlreadyCommittedIsNotAppliedAgain()
    {
        behavior.Sends = 2;

        var result = await ApplyAsync();

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.Equal(1, Assert.Single(await GadgetsAsync()).Revision);
        Assert.Single(await ReceiptsAsync());
        Assert.Single(await AuditAsync());
    }

    [Fact]
    public async Task AFailureAfterTheMutationLeavesNothing()
    {
        behavior.FailAfterWrite = true;

        await Assert.ThrowsAsync<InjectedGadgetFailure>(ApplyAsync);

        Assert.Empty(await GadgetsAsync());
        Assert.Empty(await ReceiptsAsync());
        Assert.Empty(await AuditAsync());
    }

    [Fact]
    public async Task AFailedCompletionAbortsTheMutationAndKeepsOnlyTheDiagnostic()
    {
        behavior.WriteIncorrectValue = true;

        var result = await ApplyAsync();

        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        Assert.Empty(await GadgetsAsync());
        Assert.Empty(await AuditAsync());
        Assert.Equal(nameof(DeclarationPostconditionFailed), Assert.Single(await ReceiptsAsync()).Blocker);
    }

    [Fact]
    public async Task ACommandForAnotherResourceNeverReachesItsHandler()
    {
        behavior.CommandName = "other";

        var result = await ApplyAsync();

        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        Assert.Equal(0, behavior.HandlerCalls);
        Assert.Empty(await GadgetsAsync());
        Assert.Empty(await AuditAsync());
        Assert.Equal(nameof(AutomationCommandNotCovered), Assert.Single(await ReceiptsAsync()).Blocker);
    }

    /// <summary>The command refuses before it enters the actor, so only the storage of its diagnostic sees the change.</summary>
    [Fact]
    public async Task ARefusalOfAnOutdatedPlanIsPlannedAgain()
    {
        await ApplyAsync();
        await ChangeGadgetAsync(Builders<TestGadget>.Update.Set(item => item.Value, 5));
        var attempts = 0;
        behavior.BeforeApply = async () =>
        {
            behavior.CommandName = null;
            if (++attempts == 1)
                await ChangeGadgetAsync(Builders<TestGadget>.Update.Inc(item => item.Revision, 1));
        };
        behavior.CommandName = "other";

        var result = await ApplyAsync();

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.Equal(2, attempts);
        Assert.Equal(1, Assert.Single(await GadgetsAsync()).Value);
        Assert.All(await ReceiptsAsync(), receipt => Assert.Null(receipt.Blocker));
    }

    [Fact]
    public async Task ARefusalOfAnOperationThatAlreadyCommittedReportsTheCommit()
    {
        behavior.Sends = 2;
        behavior.LastCommandName = "other";

        var result = await ApplyAsync();

        Assert.Equal(RepositoryPipelineStatus.ConfigurationApplied, result.Status);
        Assert.Equal((1, 1L), Assert.Single((await GadgetsAsync()).Select(item => (item.Value, item.Revision))));
        Assert.Null(Assert.Single(await ReceiptsAsync()).Blocker);
        Assert.Single(await AuditAsync());
    }

    [Fact]
    public async Task ARefusalOfADeclarationThatAnotherSourceTookIsAnOwnershipConflict()
    {
        await ApplyAsync();
        await ChangeGadgetAsync(Builders<TestGadget>.Update.Set(item => item.Value, 5));
        var other = ObjectId.GenerateNewId().ToString();
        var inventory = Services.GetRequiredService<IMongoCollection<ManagedDeclaration>>();
        behavior.CommandName = "other";
        behavior.BeforeApply = () => inventory.UpdateOneAsync(
            item => item.SourceId == source,
            Builders<ManagedDeclaration>.Update.Set(item => item.SourceId, other));

        var result = await ApplyAsync();

        Assert.Equal(RepositoryPipelineStatus.Blocked, result.Status);
        Assert.Equal(5, Assert.Single(await GadgetsAsync()).Value);
        Assert.Contains("OwnershipConflict", (await ReceiptsAsync()).Select(item => item.Blocker));
        // The owner keeps its successful state: the diagnostic belongs to the run that asked.
        var owned = await inventory.Find(item => item.TenantId == Data.TenantId).SingleAsync();
        Assert.Equal(other, owned.SourceId);
    }

    [Fact]
    public async Task ARemovalCommandCommitsWithTheLifecycleReceipt()
    {
        await ApplyAsync();
        await ConfirmRemovalAsync();

        Assert.Equal(RepositoryPipelineStatus.Applying, (await Pipeline.RecoverAsync(Identity)).Status);

        Assert.True(Assert.Single(await GadgetsAsync()).Deleting);
        Assert.Single(await ReceiptsAsync(), item => item.Lifecycle?.Step == GitLifecycleStep.BeginRemoval);
        var record = Assert.Single(await AuditAsync(), item => item.ActionId == GadgetAudit.Removed);
        Assert.Equal(source, Assert.IsType<AutomationAuditActorRecord>(record.Actor).SourceId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemovalCommandIsDiscardedWhenItsExecutorDoesNotCommit(bool throws)
    {
        await ApplyAsync();
        await ConfirmRemovalAsync();
        behavior.FailAfterRemoval = throws;
        behavior.BlockAfterRemoval = !throws;

        if (throws)
            await Assert.ThrowsAsync<InjectedGadgetFailure>(() => Pipeline.RecoverAsync(Identity));
        else
            Assert.Equal(RepositoryPipelineStatus.Blocked, (await Pipeline.RecoverAsync(Identity)).Status);

        Assert.Equal(2, behavior.HandlerCalls);
        Assert.False(Assert.Single(await GadgetsAsync()).Deleting);
        Assert.DoesNotContain(await ReceiptsAsync(), item => item.Lifecycle?.Step == GitLifecycleStep.BeginRemoval);
        Assert.DoesNotContain(await AuditAsync(), item => item.ActionId == GadgetAudit.Removed);
    }

    [Fact]
    public async Task AnApplyWhoseLeaseExpiredIsRefusedBeforeItsMutation()
    {
        behavior.BeforeApply = () => Pipeline.MakeRecoveryDueAsync(source);

        var result = await ApplyAsync();

        Assert.Equal(RepositoryPipelineStatus.StaleExecution, result.Status);
        Assert.Equal((1, 0), (behavior.HandlerCalls, behavior.EnteredCalls));
        Assert.Empty(await GadgetsAsync());
        Assert.Empty(await ReceiptsAsync());
        Assert.Empty(await AuditAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemovalWithoutItsApprovalIsRefusedBeforeItsMutation(bool confirmationWithdrawn)
    {
        await ApplyAsync();
        await ConfirmRemovalAsync();
        // The executor has verified the plan by now, so only the command's own check can refuse the change.
        behavior.BeforeRemoval = session => ChangePlanAsync(
            session,
            plan => confirmationWithdrawn
                ? plan with { Authorization = new GitPreviewAwaitingConfirmation() }
                : plan with
                {
                    Operations = [.. plan.Operations.Select(item => item with { Action = GitLifecycleAction.Retain })],
                });

        Assert.Equal(RepositoryPipelineStatus.StaleExecution, (await Pipeline.RecoverAsync(Identity)).Status);

        Assert.Equal((2, 1), (behavior.HandlerCalls, behavior.EnteredCalls));
        Assert.False(Assert.Single(await GadgetsAsync()).Deleting);
        Assert.DoesNotContain(await ReceiptsAsync(), item => item.Lifecycle?.Step == GitLifecycleStep.BeginRemoval);
        Assert.DoesNotContain(await AuditAsync(), item => item.ActionId == GadgetAudit.Removed);
    }

    private async Task ChangePlanAsync(
        IClientSessionHandle session,
        Func<GitLifecycleExecutionPlan, GitLifecycleExecutionPlan> change)
    {
        var run = await Pipeline.LatestAsync(source);
        var plan = Assert.IsType<GitInputLifecycle>(run.Input).Plan;
        var result = await Fixture.Database.GetCollection<GitReconciliationRun>("GitReconciliationRuns")
            .UpdateOneAsync(
                session,
                item => item.Id == run.Id,
                Builders<GitReconciliationRun>.Update.Set(item => item.Input, new GitInputLifecycle(change(plan))));
        Assert.Equal(1, result.ModifiedCount);
    }

    private Task<RepositoryPipelineResult> ApplyAsync() => Pipeline.SubmitAsync(
        Identity,
        [
            new ManifestFile(
                "gadget.yaml",
                """
                apiVersion: gitops.vpole.cloud/v1alpha1
                kind: CommandGadget
                metadata:
                  name: gadget
                spec:
                  value: 1
                """),
        ]);

    private async Task ConfirmRemovalAsync()
    {
        var current = (await Services.GetRequiredService<GitRepositorySources>().LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(current.Repository.ExternalRepositoryId, []);
        var gadget = Assert.Single(await GadgetsAsync());
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var preview = Assert.IsType<GitOperationPreview>(
            (await previews.CreateAsync(
                new CreateLifecyclePreview(
                    Identity,
                    current.Revision,
                    new GitPreviewRemoval([new GitResourceIdentity(GadgetProvider.ResourceKind, gadget.Name, gadget.Id)])),
                default)).Value);
        Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(Identity, preview.Id, preview.Revision, Data.UserId),
                TestAuditActors.User,
                default)).Value);
    }

    /// <summary>Changes this case's gadget behind the plan. Other cases keep theirs in the same collection.</summary>
    private Task ChangeGadgetAsync(UpdateDefinition<TestGadget> change) =>
        Services.GetRequiredService<IMongoCollection<TestGadget>>()
            .UpdateOneAsync(item => item.TenantId == Data.TenantId, change);

    private Task<List<TestGadget>> GadgetsAsync() => Services.GetRequiredService<IMongoCollection<TestGadget>>()
        .Find(item => item.TenantId == Data.TenantId)
        .ToListAsync();

    private Task<List<GitOperationReceipt>> ReceiptsAsync() =>
        Services.GetRequiredService<IMongoCollection<GitOperationReceipt>>()
            .Find(item => item.SourceId == source)
            .ToListAsync();

    private async Task<List<TenantAuditRecord>> AuditAsync() =>
        (await Fixture.Database.GetCollection<TenantAuditRecord>("TenantAuditRecords")
            .Find(item => item.TenantId == Data.TenantId)
            .ToListAsync())
        .Where(item => item.ActionId.StartsWith(GadgetAudit.Namespace, StringComparison.Ordinal))
        .ToList();
}

public static class GadgetAudit
{
    public const string Namespace = "test/gadgets";
    public const string Changed = Namespace + ".changed";
    public const string Removed = Namespace + ".removed";

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Changed, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(Removed, AuditVisibility.ResourceReaders, []),
        ]);

    public static ActorMutation Mutation(TestGadget gadget, string action) => new(
        gadget.TenantId,
        [new ActorAuditEntry(action, [new AuditSubject("test/gadget", gadget.Id, gadget.Name, null)], [])]);
}

public sealed class InjectedGadgetFailure : Exception;

public sealed class GadgetBehavior
{
    public int Sends { get; set; } = 1;
    public string? CommandName { get; set; }
    public string? LastCommandName { get; set; }
    public bool WriteIncorrectValue { get; set; }
    public bool FailAfterWrite { get; set; }
    public bool FailAfterRemoval { get; set; }
    public bool BlockAfterRemoval { get; set; }
    public Func<Task>? BeforeApply { get; set; }
    public Func<IClientSessionHandle, Task>? BeforeRemoval { get; set; }
    public int HandlerCalls { get; set; }
    public int EnteredCalls { get; set; }
}

public sealed record TestGadget(
    [property: BsonId] string Id,
    string TenantId,
    string Name,
    int Value,
    long Revision,
    long Fence,
    bool Deleting
);

public sealed record GadgetSaved;

public union GadgetOutcome(GadgetSaved, ActorDeclined);

public sealed record SetGadget(
    string TenantId,
    string ResourceName,
    string GadgetId,
    int Value
) : IMediatorRequest<GadgetOutcome>, ITenantResourceCommand
{
    public string ResourceKind => GadgetProvider.ResourceKind;

    public ResourceCommandEffect Effect => ResourceCommandEffect.Apply;
}

public sealed record RemoveGadget(
    string TenantId,
    string ResourceName,
    string GadgetId
) : IMediatorRequest<GadgetOutcome>, ITenantResourceCommand
{
    public string ResourceKind => GadgetProvider.ResourceKind;

    public ResourceCommandEffect Effect => ResourceCommandEffect.Remove;
}

public sealed class SetGadgetHandler(
    CommandTransactions transactions,
    IActorTransaction actor,
    IMongoCollection<TestGadget> gadgets,
    GadgetBehavior behavior
) : IMediatorOutcomeHandler<SetGadget, GadgetOutcome>
{
    public Task<GadgetOutcome> HandleAsync(SetGadget request, CancellationToken cancellationToken = default)
    {
        behavior.HandlerCalls++;
        return transactions.InvokeOutcomeAsync<GadgetOutcome>(
            async (tx, ct) =>
            {
                if (await actor.EnterAsync(tx.Session, ct) is ActorDeclined notEntered)
                    return tx.Abort(notEntered);

                behavior.EnteredCalls++;
                var current = await gadgets.Find(tx.Session, item => item.Id == request.GadgetId)
                    .FirstOrDefaultAsync(ct);
                var next = new TestGadget(
                    request.GadgetId,
                    request.TenantId,
                    request.ResourceName,
                    behavior.WriteIncorrectValue ? 999 : request.Value,
                    (current?.Revision ?? 0) + 1,
                    current?.Fence ?? 0,
                    false);
                await gadgets.ReplaceOneAsync(
                    tx.Session,
                    item => item.Id == next.Id,
                    next,
                    new ReplaceOptions { IsUpsert = true },
                    ct);

                if (await actor.CompleteAsync(GadgetAudit.Mutation(next, GadgetAudit.Changed), tx.Session, ct) is
                    ActorDeclined notCompleted)
                    return tx.Abort(notCompleted);
                if (behavior.FailAfterWrite)
                    throw new InjectedGadgetFailure();
                return tx.Commit(new GadgetSaved());
            },
            cancellationToken);
    }
}

public sealed class RemoveGadgetHandler(
    CommandTransactions transactions,
    IActorTransaction actor,
    IMongoCollection<TestGadget> gadgets,
    GadgetBehavior behavior
) : IMediatorOutcomeHandler<RemoveGadget, GadgetOutcome>
{
    public Task<GadgetOutcome> HandleAsync(RemoveGadget request, CancellationToken cancellationToken = default)
    {
        behavior.HandlerCalls++;
        Assert.True(transactions.IsJoined);
        return transactions.InvokeOutcomeAsync<GadgetOutcome>(
            async (tx, ct) =>
            {
                if (await actor.EnterAsync(tx.Session, ct) is ActorDeclined notEntered)
                    return tx.Abort(notEntered);

                behavior.EnteredCalls++;
                var current = await gadgets.Find(tx.Session, item => item.Id == request.GadgetId).SingleAsync(ct);
                await gadgets.UpdateOneAsync(
                    tx.Session,
                    item => item.Id == request.GadgetId,
                    Builders<TestGadget>.Update.Set(item => item.Deleting, true).Inc(item => item.Revision, 1),
                    cancellationToken: ct);

                if (await actor.CompleteAsync(GadgetAudit.Mutation(current, GadgetAudit.Removed), tx.Session, ct) is
                    ActorDeclined notCompleted)
                    return tx.Abort(notCompleted);
                if (behavior.FailAfterRemoval)
                    throw new InjectedGadgetFailure();
                return tx.Commit(new GadgetSaved());
            },
            cancellationToken);
    }
}

public sealed class GadgetProvider(
    IMediator mediator,
    IGitOperationCommands commands,
    IMongoCollection<TestGadget> gadgets,
    GadgetBehavior behavior
) : ITransactionalDeclarativeResourceProvider, IDeclarativeResourceLifecycleProvider
{
    public const string ResourceKind = "CommandGadget";

    public string Kind => ResourceKind;

    public string DescribeFailure(IDeclarationFailure failure) => ((CommandRejected)failure).Code;

    public JsonElement NormalizeAndValidate(JsonElement spec) =>
        DeclarationJson.Write(DeclarationJson.Read<GadgetSpec>(spec));

    public IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec) =>
        [new(DeclarationPhase.Prepare, [])];

    public Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct) => commands.RunAsync(
        operation,
        async token =>
        {
            var command = new SetGadget(
                operation.Context.TenantId,
                behavior.CommandName ?? operation.Declaration.Address.Name,
                operation.ResourceId,
                DeclarationJson.Read<GadgetSpec>(operation.Declaration.Spec).Value);
            if (behavior.BeforeApply is { } beforeApply)
                await beforeApply();
            for (var sent = 1; sent < behavior.Sends; sent++)
                _ = await mediator.Send(command, token);
            var outcome = await mediator.Send(
                command with { ResourceName = behavior.LastCommandName ?? command.ResourceName },
                token);
            return outcome.Value switch
            {
                PipelineRejected rejected => new GitOperationResult(
                    operation.ResourceId,
                    new CommandRejected(rejected.Reason.GetType().Name)),
                GadgetOutcome { Value: GitActorDeclined declined } => declined.Result,
                _ => new GitOperationResult(operation.ResourceId, Changed: true),
            };
        },
        ct);

    public async Task<RemoveLifecycleResourceOutcome> RemoveAsync(
        RemoveLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (behavior.BeforeRemoval is { } beforeRemoval)
            await beforeRemoval(session);
        var outcome = await mediator.Send(
            new RemoveGadget(
                request.Authority.TenantId,
                request.Resource.Address.Name,
                request.Resource.ResourceId),
            cancellationToken);
        if (outcome.Value is not GadgetOutcome { Value: GadgetSaved })
            return new StaleGitExecution();
        return behavior.BlockAfterRemoval
            ? new DeclarationReadBlocked(new GitLifecycleDependencyRetained())
            : new GitLifecycleRemovalRequested();
    }

    public async Task<string?> ResolveAsync(
        ResolveDeclaredResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct) => (await gadgets.Find(
            session,
            item => item.TenantId == request.TenantId && item.Name == request.Name)
        .FirstOrDefaultAsync(ct))?.Id;

    public async Task<ReadCurrentDeclarationOutcome> ReadCurrentAsync(
        ReadCurrentDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        // A preview has no operation yet and reads by address.
        var current = request.Operation is { } operation
            ? await FindAsync(request.TenantId, operation.ResourceId, session, cancellationToken)
            : await gadgets.Find(
                    session,
                    item => item.TenantId == request.TenantId && item.Name == request.Address.Name)
                .FirstOrDefaultAsync(cancellationToken);
        return current is null
            ? new CurrentDeclarationMissing()
            : new CurrentDeclaration(
                current.Id,
                Version(current),
                Projection(current.Value),
                DeclarationConfigurationState.Configured);
    }

    public Task<ProjectDesiredDeclarationOutcome> ProjectDesiredAsync(
        ProjectDesiredDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken) => Task.FromResult<ProjectDesiredDeclarationOutcome>(
        Projection(DeclarationJson.Read<GadgetSpec>(request.Declaration.Spec).Value));

    public async Task<FenceDeclarationOutcome> FenceAsync(
        FenceDeclarationRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        if (request.Expected.Documents.SingleOrDefault() is not { } expected)
            return new DeclarationFenced();
        var result = await gadgets.UpdateOneAsync(
            session,
            item => item.Id == request.Operation.ResourceId && item.Revision == expected.Revision,
            Builders<TestGadget>.Update.Inc(item => item.Fence, 1),
            cancellationToken: cancellationToken);
        return result.ModifiedCount == 1 ? new DeclarationFenced() : new DeclarationPreconditionsChanged();
    }

    public async Task<ReadLifecycleResourceOutcome> ReadLifecycleAsync(
        ReadLifecycleResourceRequest request,
        IClientSessionHandle session,
        CancellationToken cancellationToken)
    {
        var current = await FindAsync(request.TenantId, request.Resource.ResourceId, session, cancellationToken);
        return current is null
            ? new GitLifecycleResourceAbsent()
            : new GitLifecycleResourceSnapshot(
                request.Resource,
                Version(current),
                current.Deleting ? GitLifecyclePresence.Deleting : GitLifecyclePresence.Active,
                GitLifecycleProtection.ConfigurationOnly,
                GitLifecycleVersionSemantics.ObservedDocuments);
    }

    private Task<TestGadget?> FindAsync(
        string tenantId,
        string id,
        IClientSessionHandle session,
        CancellationToken ct) => gadgets.Find(session, item => item.TenantId == tenantId && item.Id == id)
        .FirstOrDefaultAsync(ct)!;

    private static DeclarationVersionToken Version(TestGadget gadget) =>
        new([new DeclarationDocumentVersion(gadget.Id, gadget.Revision)]);

    private static DeclarationProjection Projection(int value) => new(
        DeclarationJson.Write(new { }),
        DeclarationJson.Write(new GadgetSpec(value)));

    private sealed record GadgetSpec(
        int Value
    );

    private sealed record CommandRejected(
        string Code
    ) : IDeclarationFailure;
}
