// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;
using Pole.ASP.Helpers;
using Pole.Features.Audit.Contracts;
using Pole.Features.Functions.Application.Common;
using Pole.Features.Functions.Domain;

namespace Pole.Features.Functions.Application.Auditing;

/// <summary>
///     Function App audit actions. Values are stored for the image tag, compute profile and instance bounds.
///     Environment variables, Secret references, handlers, triggers and resource sizes are recorded by field
///     name only, so their names and values never reach a record.
/// </summary>
internal static class FunctionAudit
{
    public const string Namespace = "pole/function-app";
    public const string Created = Namespace + ".created";
    public const string Updated = Namespace + ".updated";
    public const string Redeployed = Namespace + ".redeployed";
    public const string DeletionRequested = Namespace + ".deletion-requested";
    public const string InvocationRetried = Namespace + ".invocation-retried";
    public const string InvocationStarted = Namespace + ".run-started";

    public const string ImageTagField = "image.tag";
    public const string ImageField = "image";
    public const string ComputeProfileField = "computeProfile";
    public const string MinInstancesField = "scaling.minInstances";
    public const string MaxInstancesField = "scaling.maxInstances";
    public const string ScalingField = "scaling";
    public const string ResourcesField = "resources";
    public const string EnvironmentVariablesField = "environmentVariables";
    public const string SecretReferencesField = "secretReferences";
    public const string InternetAccessField = "internetAccess";
    public const string HandlersField = "handlers";
    public const string TagsField = "tags";

    /// <summary>Subject type of one invocation, named by its ID.</summary>
    public const string InvocationSubjectType = "pole/function-invocation";

    private static readonly string[] ValueFields =
        [ImageTagField, ComputeProfileField, MinInstancesField, MaxInstancesField, InternetAccessField];

    public static TenantAuditActions Actions { get; } = new(
        Namespace,
        [
            new TenantAuditAction(Created, AuditVisibility.ResourceReaders, ValueFields),
            new TenantAuditAction(Updated, AuditVisibility.ResourceReaders, ValueFields),
            new TenantAuditAction(Redeployed, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(DeletionRequested, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(InvocationRetried, AuditVisibility.ResourceReaders, []),
            new TenantAuditAction(InvocationStarted, AuditVisibility.ResourceReaders, []),
        ]);

    public static AuditActor User(CurrentUser user) => new AuditUserActor(user.UserId, user.Email);

    public static AuditSubject Subject(FunctionApp app) => new(
        FunctionResourceDeployment.ResourceType.Value,
        app.Id,
        app.Name,
        app.ResourceGroupId);

    public static AppendTenantAuditRecordRequest Record(
        FunctionApp app,
        string actionId,
        AuditActor actor,
        IReadOnlyList<AuditChange>? changes = null) =>
        new(app.TenantId, actionId, actor, [Subject(app)], changes ?? []);

    /// <summary>A record whose actor the command's scope supplies through <see cref="IActorTransaction" />.</summary>
    public static ActorAuditEntry Entry(
        FunctionApp app,
        string actionId,
        IReadOnlyList<AuditChange>? changes = null) => new(actionId, [Subject(app)], changes ?? []);

    public static AppendTenantAuditRecordRequest InvocationRecord(
        FunctionApp app,
        string actionId,
        string invocationId,
        AuditActor actor) => new(
        app.TenantId,
        actionId,
        actor,
        [Subject(app), new AuditSubject(InvocationSubjectType, invocationId, invocationId, app.ResourceGroupId)],
        []);

    /// <summary>Compute profile of a Function App prepared from a declaration, before any revision exists.</summary>
    public static IReadOnlyList<AuditChange> PreparedChanges(string computeProfile) =>
        [AuditChange.WithValues(ComputeProfileField, null, computeProfile)];

    /// <summary>Initial image tag, compute profile, instance bounds and internet access of a new Function App.</summary>
    public static IReadOnlyList<AuditChange> CreationChanges(FunctionRevisionSpec spec, string computeProfile) =>
    [
        AuditChange.WithValues(ImageTagField, null, spec.Image.Tag),
        AuditChange.WithValues(ComputeProfileField, null, computeProfile),
        AuditChange.WithValues(MinInstancesField, null, Number(spec.Scaling.MinInstances)),
        AuditChange.WithValues(MaxInstancesField, null, Number(spec.Scaling.MaxInstances)),
        .. InitialInternetAccess(spec),
    ];

    /// <summary>
    ///     Fields a declaration's configuration changes. A Function App prepared from a declaration has no
    ///     revision yet, so its first configuration records its initial values. Compute profiles are compared
    ///     by ID and recorded by display name.
    /// </summary>
    public static IReadOnlyList<AuditChange> DeclarationChanges(
        FunctionRevisionSpec? before,
        FunctionRevisionSpec after,
        (string Id, string Name) computeBefore,
        (string Id, string Name) computeAfter,
        ImmutableHashSet<string> tagsBefore,
        ImmutableHashSet<string> tagsAfter)
    {
        var changes = new List<AuditChange>();
        if (computeBefore.Id != computeAfter.Id)
            changes.Add(AuditChange.WithValues(ComputeProfileField, computeBefore.Name, computeAfter.Name));
        if (before is not null)
        {
            changes.AddRange(RevisionChanges(before, after, tagsBefore, tagsAfter));
            return changes;
        }

        changes.Add(AuditChange.WithValues(ImageTagField, null, after.Image.Tag));
        changes.Add(AuditChange.WithValues(MinInstancesField, null, Number(after.Scaling.MinInstances)));
        changes.Add(AuditChange.WithValues(MaxInstancesField, null, Number(after.Scaling.MaxInstances)));
        changes.AddRange(InitialInternetAccess(after));
        if (!after.Configuration.EnvironmentVariables.IsEmpty)
            changes.Add(AuditChange.Named(EnvironmentVariablesField));
        if (!after.Configuration.SecretReferences.IsEmpty)
            changes.Add(AuditChange.Named(SecretReferencesField));
        if (!after.Handlers.IsEmpty)
            changes.Add(AuditChange.Named(HandlersField));
        if (!tagsBefore.SetEquals(tagsAfter))
            changes.Add(AuditChange.Named(TagsField));
        return changes;
    }

    /// <summary>Changed fields between the latest accepted configuration and a new revision.</summary>
    public static IReadOnlyList<AuditChange> RevisionChanges(
        FunctionRevisionSpec before,
        FunctionRevisionSpec after,
        ImmutableHashSet<string> tagsBefore,
        ImmutableHashSet<string> tagsAfter)
    {
        var changes = new List<AuditChange>();
        if (before.Image.Server != after.Image.Server || before.Image.Name != after.Image.Name)
            changes.Add(AuditChange.Named(ImageField));
        if (before.Image.Tag != after.Image.Tag)
            changes.Add(AuditChange.WithValues(ImageTagField, before.Image.Tag, after.Image.Tag));
        if (before.Scaling.MinInstances != after.Scaling.MinInstances)
            changes.Add(
                AuditChange.WithValues(
                    MinInstancesField,
                    Number(before.Scaling.MinInstances),
                    Number(after.Scaling.MinInstances)));
        if (before.Scaling.MaxInstances != after.Scaling.MaxInstances)
            changes.Add(
                AuditChange.WithValues(
                    MaxInstancesField,
                    Number(before.Scaling.MaxInstances),
                    Number(after.Scaling.MaxInstances)));
        if (before.Scaling with { MinInstances = 0, MaxInstances = 0 } !=
            after.Scaling with { MinInstances = 0, MaxInstances = 0 })
            changes.Add(AuditChange.Named(ScalingField));
        if (before.InternetAccess != after.InternetAccess)
            changes.Add(
                AuditChange.WithValues(InternetAccessField, Flag(before.InternetAccess), Flag(after.InternetAccess)));
        if (before.Resources != after.Resources)
            changes.Add(AuditChange.Named(ResourcesField));
        if (!SameEntries(before.Configuration.EnvironmentVariables, after.Configuration.EnvironmentVariables))
            changes.Add(AuditChange.Named(EnvironmentVariablesField));
        if (!SameEntries(before.Configuration.SecretReferences, after.Configuration.SecretReferences))
            changes.Add(AuditChange.Named(SecretReferencesField));
        if (!SameHandlers(before.Handlers, after.Handlers))
            changes.Add(AuditChange.Named(HandlersField));
        if (!tagsBefore.SetEquals(tagsAfter))
            changes.Add(AuditChange.Named(TagsField));
        return changes;
    }

    private static AuditChange[] InitialInternetAccess(FunctionRevisionSpec spec) => spec.InternetAccess
        ? [AuditChange.WithValues(InternetAccessField, null, Flag(value: true))]
        : [];

    private static string Flag(bool value) => value ? "true" : "false";

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static bool SameEntries<TValue>(
        IReadOnlyDictionary<string, TValue> before,
        IReadOnlyDictionary<string, TValue> after) => before.Count == after.Count &&
        before.All(entry => after.TryGetValue(entry.Key, out var value) && Equals(value, entry.Value));

    /// <summary>
    ///     Handlers hold sets, so they are compared by value, ignoring the trigger IDs and schedule versions that
    ///     vPole assigns.
    /// </summary>
    private static bool SameHandlers(
        ImmutableList<FunctionHandlerSpec> before,
        ImmutableList<FunctionHandlerSpec> after) => before.Count == after.Count &&
        before.Zip(after).All(pair => SameHandler(pair.First, pair.Second));

    private static bool SameHandler(FunctionHandlerSpec before, FunctionHandlerSpec after) =>
        before.Name == after.Name && before.MaxConcurrencyPerInstance == after.MaxConcurrencyPerInstance &&
        (before.Trigger, after.Trigger) switch
        {
            (HttpFunctionTriggerSpec left, HttpFunctionTriggerSpec right) => left.Route == right.Route &&
                left.Exposure == right.Exposure && left.Methods.SetEquals(right.Methods),
            (TimerFunctionTriggerSpec left, TimerFunctionTriggerSpec right) => left.Cron == right.Cron &&
                left.TimeZone == right.TimeZone && left.ConcurrencyPolicy == right.ConcurrencyPolicy &&
                left.MisfirePolicy == right.MisfirePolicy && left.Retry.MaxAttempts == right.Retry.MaxAttempts &&
                left.Retry.BackoffSeconds.SequenceEqual(right.Retry.BackoffSeconds),
            _ => false,
        };
}
