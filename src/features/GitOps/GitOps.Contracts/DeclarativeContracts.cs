// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MongoDB.Driver;
using Pole.Features.GitOps.Primitives;
using Pole.Workloads;

namespace Pole.Features.GitOps.Contracts;

public sealed record ResourceAddress(
    string Kind,
    string Name
);

public sealed record DeclarationDependency(
    ResourceAddress Resource,
    DeclarationPhase Phase
);

public sealed record DeclarationStep(
    DeclarationPhase Phase,
    IReadOnlyList<DeclarationDependency> Dependencies
);

public sealed record DeclarationDiagnostic(
    string File,
    int Document,
    string Field,
    string Code
);

/// <param name="FixedAtCreation">The resource never changes this reference, so another target means another resource.</param>
public sealed record DeclaredReference(
    ResourceAddress Target,
    string Field,
    string? RequiredKey = null,
    bool RequiresAccess = false,
    bool FixedAtCreation = false
)
{
    /// <summary>The isolation scope that a resource is created in. No kind moves a resource to another one.</summary>
    public static DeclaredReference ToIsolationScope(string name, string field) => new(
        new ResourceAddress("IsolationScope", name),
        field,
        FixedAtCreation: true);
}

public sealed record DeclarationExclusiveRelation(
    string Relation,
    ResourceAddress Left,
    ResourceAddress Right
);

public sealed record DeclarationKeyGrant(
    ResourceAddress Consumer,
    ResourceAddress Target,
    IReadOnlyList<string> Keys,
    bool AllKeys
);

public sealed record DeclarationFacts(
    ResourceAddress? Scope,
    IReadOnlyList<string> Keys,
    IReadOnlyList<DeclaredReference> References,
    IReadOnlyList<DeclarationExclusiveRelation> ExclusiveRelations,
    IReadOnlyList<DeclarationKeyGrant> AccessGrants,
    bool ReferencesShareScope = true
)
{
    /// <summary>What the resource is created in for good: its resource group and what else is fixed.</summary>
    public IEnumerable<ResourceAddress> Placement =>
        References.Where(item => item.FixedAtCreation).Select(item => item.Target).Concat(Scope is null ? [] : [Scope]);
}

public sealed record CompiledDeclaration(
    ResourceAddress Address,
    JsonElement Spec,
    string Hash,
    IReadOnlyList<DeclarationStep> Steps,
    string File,
    int Document
);

// The worker creates this authority from its persisted run and current lease, never from a user payload.
public sealed record GitExecutionAuthority(
    long ConfigurationRevision,
    long Generation,
    string WorkerId,
    long Attempt,
    string Commit
);

public sealed record GitMutationContext(
    string TenantId,
    string SourceId,
    string RunId,
    long Fence,
    string SourceUrl,
    GitExecutionAuthority Authority
);

public sealed record GitResourceStatus(
    string SourceId,
    string SourceUrl,
    string? Blocker,
    bool PendingRemoval,
    bool ConfigurationApplied
);

public sealed record GitOperationResult(
    string ResourceId,
    IDeclarationFailure? Failure = null,
    bool Changed = false
)
{
    public bool Applied => Failure is null;
}

public sealed record GitOperationInput(
    GitMutationContext Context,
    CompiledDeclaration Declaration,
    DeclarationPhase Phase,
    string ResourceId
);

public sealed record GitOperation(
    GitOperationInput Input,
    DeclarationExecutionPlan Plan
)
{
    public GitMutationContext Context => Input.Context;
    public CompiledDeclaration Declaration => Input.Declaration;
    public DeclarationPhase Phase => Input.Phase;
    public string ResourceId => Input.ResourceId;
}

public interface IDeclarativeResourceProvider
{
    string Kind { get; }

    int MaximumNameLength => ResourceTechnicalName.MaximumLength;

    string DescribeFailure(IDeclarationFailure failure) =>
        throw new InvalidOperationException("The provider must map its own typed declaration failures.");

    DeclarationFacts Facts(JsonElement spec) => new(null, [], [], [], []);
    JsonElement NormalizeAndValidate(JsonElement spec);
    IReadOnlyList<DeclarationStep> Steps(ResourceAddress address, JsonElement spec);

    Task<string?> ResolveAsync(
        ResolveDeclaredResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct);

    Task<GitOperationResult> ApplyAsync(GitOperation operation, CancellationToken ct);
}

// Begin, mutation and Complete must share the provider's transaction. Begin performs a real
// source fence write and claims the tenant-wide address, serializing obsolete workers and owners.
public interface IGitOpsMutations
{
    Task<GitOperationResult> ExecuteAsync(
        GitOperation operation,
        Func<IClientSessionHandle, CancellationToken, Task<GitOperationResult>> mutation,
        CancellationToken ct);

    Task<GitOperationResult?> BeginAsync(
        GitOperation operation,
        IClientSessionHandle session,
        CancellationToken ct);

    Task<GitOperationResult> CompleteAsync(
        CompleteGitOperationRequest request,
        IClientSessionHandle session,
        CancellationToken ct);

    Task<bool> AuthorizeAsync(
        AuthorizeGitResourceMutationRequest request,
        IClientSessionHandle session,
        CancellationToken ct);

    Task<string?> ResolveAsync(
        ResolveGitResourceRequest request,
        IClientSessionHandle session,
        CancellationToken ct);

    Task<string?> ResolveAcceptedAsync(
        ResolveAcceptedGitReferenceRequest request,
        IClientSessionHandle session,
        CancellationToken ct);

    Task<PinGitReferenceOutcome> PinReferenceAsync(PinGitReferenceRequest request, CancellationToken ct);

    Task<IReadOnlyDictionary<string, GitResourceStatus>> StatusesAsync(
        LoadGitResourceStatusesRequest request,
        CancellationToken ct);

    Task<GitResourceStatus?> StatusAsync(LoadGitResourceStatusRequest request, CancellationToken ct);
}

public static class DeclarationJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RequireDiscriminator } },
    };

    public static T Read<T>(JsonElement value)
        where T : class => value.Deserialize<T>(Options) ?? throw new JsonException("A spec object is required.");

    public static JsonElement Write<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    public static void Require([DoesNotReturnIf(false)] bool condition, string field)
    {
        if (!condition)
            throw new DeclarationSchemaException(field);
    }

    /// <summary>
    ///     Refuses a name that its kind does not allow. The code of a longer one has the limit, because kinds differ and
    ///     a diagnostic has no other text. So the length comes first: the general rule also refuses very long names.
    /// </summary>
    public static void RequireName([NotNull] string? name, int maximum)
    {
        if (name?.Length > maximum)
            throw new DeclarationSchemaException(
                DeclarationFieldPaths.MetadataName,
                string.Create(CultureInfo.InvariantCulture, $"{DeclarationSchemaException.NameLongerThan}{maximum}"));
        if (name is null || !DeclarationNames.Valid(name))
            throw new DeclarationSchemaException(DeclarationFieldPaths.MetadataName);
    }

    /// <summary>
    ///     Refuses a field that a manifest could have before. Without this check it would be reported as an unknown
    ///     field, which does not name it.
    /// </summary>
    public static void RefuseRemoved(JsonElement spec, string field)
    {
        var value = spec;
        foreach (var name in field.Split('.').Skip(1))
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value))
                return;

        throw new DeclarationSchemaException(field, DeclarationSchemaException.FieldRemoved);
    }

    /// <summary>
    /// Makes a missing type discriminator invalid JSON, like an unknown one. The serializer creates the abstract base
    /// type only when it found no discriminator, and otherwise fails with a <see cref="NotSupportedException" />,
    /// which looks like an infrastructure failure. Writing does not create objects.
    /// </summary>
    private static void RequireDiscriminator(JsonTypeInfo info)
    {
        if (info.Type.IsAbstract && info is
            {
                Kind: JsonTypeInfoKind.Object, CreateObject: null, PolymorphismOptions: { } polymorphism,
            })
        {
            var discriminator = polymorphism.TypeDiscriminatorPropertyName;
            info.CreateObject = () => throw new JsonException($"The type discriminator '{discriminator}' is required.");
        }
    }
}

public sealed class DeclarationSchemaException(
    string field,
    string code = DeclarationSchemaException.InvalidDeclaration
) : Exception
{
    public const string FieldRemoved = "FieldRemoved";

    public const string InvalidDeclaration = "InvalidDeclaration";

    /// <summary>Followed by the limit, as in <c>NameLongerThan30</c>.</summary>
    public const string NameLongerThan = "NameLongerThan";

    public string Code { get; } = code;

    public string Field { get; } = field;
}

public sealed record ResolveDeclaredResourceRequest(
    string TenantId,
    string Name
);

public sealed record CompleteGitOperationRequest(
    GitOperation Operation,
    GitOperationResult Result
);

public sealed record AuthorizeGitResourceMutationRequest(
    string TenantId,
    string Kind,
    string ResourceId,
    GitMutationContext? Context = null,
    GitLifecycleAuthority? Lifecycle = null,
    GitLifecycleMutationEffect? LifecycleEffect = null
);

public sealed record ResolveGitResourceRequest(
    string TenantId,
    ResourceAddress Address
);

public sealed record LoadGitResourceStatusesRequest(
    string TenantId,
    string Kind,
    IReadOnlyCollection<string> ResourceIds
);

public sealed record LoadGitResourceStatusRequest(
    string TenantId,
    string Kind,
    string ResourceId
);
