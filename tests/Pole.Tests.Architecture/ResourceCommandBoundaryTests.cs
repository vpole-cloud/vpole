// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Pole.Tests.Architecture;

/// <summary>
///     A feature with shared commands changes its resources only through them: an HTTP endpoint and a declaration send
///     the same command, so both entries apply the same rules, audit and events. A declaration may read, and may fence
///     what its plan relies on.
/// </summary>
public sealed class ResourceCommandBoundaryTests
{
    /// <summary>Features whose REST and GitOps mutations are already shared.</summary>
    private static readonly string[] Features =
        ["RedisServices", "SeaweedFS", "ResourceConnections", "Secrets", "Backups", "Functions", "WebServices"];

    /// <summary>
    ///     Endpoints of operations that only a user has: Git declares neither buckets nor credentials, and it neither makes
    ///     nor restores a copy, nor forgets the archive of a stopped policy. For a function it neither runs a timer by hand,
    ///     nor repeats a failed run or the newest configuration. A web service gets its image tag from a pipeline with a
    ///     token, a redeploy or rollback repeats a stored configuration, and a hostname is a resource of Domains with a
    ///     declaration of its own.
    /// </summary>
    private static readonly string[] UserOnlyEndpoints =
    [
        "src/features/Backups/Backups.Application/Endpoints/Archives/ForgetBackupArchive.cs",
        "src/features/Backups/Backups.Application/Endpoints/Operations/RestoreBackup.cs",
        "src/features/Backups/Backups.Application/Endpoints/Operations/RunBackup.cs",
        "src/features/Functions/Functions.Application/Endpoints/RedeployFunctionApp.cs",
        "src/features/Functions/Functions.Application/Endpoints/RetryFunctionInvocation.cs",
        "src/features/Functions/Functions.Application/Endpoints/RunFunctionTimer.cs",
        "src/features/SeaweedFS/SeaweedFS.Application/Endpoints/Buckets/",
        "src/features/SeaweedFS/SeaweedFS.Application/Endpoints/Services/GetSeaweedFSCredentials.cs",
        "src/features/WebServices/WebServices.Application/Endpoints/DeploymentTokens/",
        "src/features/WebServices/WebServices.Application/Endpoints/Hostnames/",
        "src/features/WebServices/WebServices.Application/Endpoints/Releases/RedeployWebService.cs",
        "src/features/WebServices/WebServices.Application/Endpoints/Releases/RollbackWebService.cs",
        "src/features/WebServices/WebServices.Application/Endpoints/UpdateWebServiceImageTag.cs",
    ];

    private const string CollectionWrite
        = "^(Insert(One|Many)|Update(One|Many)|ReplaceOne|Delete(One|Many)|FindOneAnd(Update|Replace|Delete)|BulkWrite)(Async)?$";

    /// <summary>
    ///     What an entry may be given besides its own types: a named read or planning fence, the mediator, and the shared
    ///     services that plan, authorize or record a Git operation. Anything else might change a resource, so a new
    ///     service is added here deliberately. <c>NameAdoptedSecretBinding</c> and <c>BindAdoptedWebServicePlacement</c> do
    ///     write: they are steps inside the transaction of an adoption, and no user can send them. The settings of deleted
    ///     resources only say how long a plan would wait.
    /// </summary>
    private const string AllowedService
        = @"^((Load|Find|Resolve|Select|Fence)[A-Z]\w*|IMongoCollection<\w+>|IMediator|IActorContext|SeaweedFSQueries|DescribeFunctionRevisions|FunctionPublicAddress|Backup(Archive|Destination|Policy)Queries|AuthorizedNames|ITenantPermissionEvaluator|IGitOpsMutations|IGitOperationCommands|IGitLifecyclePlanGuard|MongoRunTransaction|ResourceGroupLocators|ResourceConnectionEndpointCatalog|ResourceConnectionTopologyAdmission|SecretBindingConsumerCatalog|SecretPlanningFence|ReadWebService(Releases|SourceBuilds)|NameAdoptedSecretBinding|BindAdoptedWebServicePlacement|TimeProvider|IOptions<DeletedResourceSettings>)$";

    [Fact]
    public void Entries_change_resources_only_through_commands()
    {
        foreach (var feature in Features)
        {
            var entries = ArchitectureSources.ProductionCSharp()
                .Where(source => IsEntry(source.RelativePath, feature) && !IsUserOnly(source.RelativePath))
                .ToArray();

            Assert.Contains(entries, source => source.RelativePath.Contains("/Endpoints/", StringComparison.Ordinal));
            Assert.Contains(
                entries,
                source => source.RelativePath.Contains("/Declarations/", StringComparison.Ordinal));
            var own = DeclaredTypes(entries);
            Assert.Empty(entries.SelectMany(entry => Violations(entry, own)));
        }
    }

    [Fact]
    public void Every_exception_still_exists()
    {
        var paths = ArchitectureSources.ProductionCSharp().Select(source => source.RelativePath).ToArray();
        Assert.All(
            UserOnlyEndpoints,
            exception => Assert.Contains(paths, path => path.StartsWith(exception, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("IMongoCollection<Item> items", "RunAsync", "await items.UpdateOneAsync(filter, update);", true)]
    [InlineData("IMongoCollection<Item> items", "RunAsync", "await items.DeleteOneAsync(session, filter);", true)]
    [InlineData("PersistUpdatedItem persist", "RunAsync", "await persist(session, item);", true)]
    [InlineData("RequestResourceDeploymentDeletion delete", "RunAsync", "await delete(session, item);", true)]
    [InlineData("StoreOutboxWrites store", "RunAsync", "await store(session, writes);", true)]
    [InlineData("IMediator mediator", "RunAsync", "await mediator.Send(new DeleteItem());", false)]
    [InlineData("IMongoCollection<Item> items", "RunAsync", "await items.Find(filter).SingleAsync();", false)]
    [InlineData("IMongoCollection<Item> items", "FenceAsync", "await items.UpdateOneAsync(filter, fence);", false)]
    [InlineData("ItemProvisioning provisioning", "RunAsync", "await provisioning.StartAsync();", true)]
    [InlineData("LoadItem load", "RunAsync", "await load(id);", false)]
    [InlineData("IOptions<DeletedResourceSettings> settings", "RunAsync", "Use(settings.Value.Retention);", false)]
    [InlineData("IOptions<ItemSettings> settings", "RunAsync", "Use(settings.Value);", true)]
    [InlineData("ItemPlanner planner", "RunAsync", "await planner.PlanAsync();", false)]
    public void Guard_recognizes_a_change_outside_a_command(
        string service,
        string method,
        string statement,
        bool rejected)
    {
        var source = new ArchitectureSource(
            "src/features/Sample/Sample.Application/Declarations/Entry.cs",
            CSharpSyntaxTree.ParseText(
                $$"""
                  internal sealed class Entry({{service}})
                  {
                      public async Task {{method}}() { {{statement}} }
                  }

                  internal sealed class ItemPlanner;
                  """));

        Assert.Equal(rejected, Violations(source, DeclaredTypes([source])).Any());
    }

    /// <summary>ASP.NET Core also takes a route parameter without an attribute from the services.</summary>
    [Theory]
    [InlineData("[FromServices] PersistItem persist", true)]
    [InlineData("PersistItem persist", true)]
    [InlineData("[Description(\"Saves\")] PersistItem persist", true)]
    [InlineData("[FromServices] IMediator mediator", false)]
    [InlineData("IMediator mediator", false)]
    [InlineData("[AsParameters] ItemRequest request", false)]
    [InlineData("[FromBody] ItemBody body", false)]
    [InlineData("CancellationToken ct", false)]
    public void Guard_recognizes_a_service_of_a_route(string parameter, bool rejected)
    {
        var source = new ArchitectureSource(
            "src/features/Sample/Sample.Application/Endpoints/Entry.cs",
            CSharpSyntaxTree.ParseText(
                $$"""
                  internal static class Entry
                  {
                      public static void Map(IEndpointRouteBuilder app)
                      {
                          app.MapPost("/", async ({{parameter}}) => await Task.CompletedTask).WithName("Create");
                          items.Select((Item item) => item.Name);
                      }
                  }
                  """));

        Assert.Equal(rejected, Violations(source, DeclaredTypes([source])).Any());
    }

    /// <summary>A marked service counts wherever a route may take it from.</summary>
    [Theory]
    [InlineData("static Task Create([FromServices] PersistItem persist) => Task.CompletedTask;")]
    [InlineData("static void Map() { Task Create([FromServices] PersistItem persist) => Task.CompletedTask; }")]
    [InlineData("static void Map() { var create = async ([FromServices] PersistItem persist) => await persist(); }")]
    [InlineData("sealed record ItemRequest([FromServices] PersistItem Persist);")]
    [InlineData("static Task Create([FromKeyedServices(\"items\")] PersistItem persist) => Task.CompletedTask;")]
    public void Guard_recognizes_a_marked_service_outside_a_route_lambda(string member)
    {
        var source = new ArchitectureSource(
            "src/features/Sample/Sample.Application/Endpoints/Entry.cs",
            CSharpSyntaxTree.ParseText($"internal static class Entry {{ {member} }}"));

        Assert.NotEmpty(Violations(source, DeclaredTypes([source])));
    }

    private static bool IsUserOnly(string path) =>
        UserOnlyEndpoints.Any(exception => path.StartsWith(exception, StringComparison.Ordinal));

    private static bool IsEntry(string path, string feature) =>
        path.StartsWith($"src/features/{feature}/{feature}.Application/Endpoints/", StringComparison.Ordinal) ||
        path.StartsWith($"src/features/{feature}/{feature}.Application/Declarations/", StringComparison.Ordinal);

    private static HashSet<string> DeclaredTypes(IEnumerable<ArchitectureSource> entries) => entries
        .SelectMany(source => source.Root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        .Select(type => type.Identifier.ValueText)
        .ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Violations(ArchitectureSource source, HashSet<string> own)
    {
        var writes = source.Root
            .DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>()
            .Where(member => Regex.IsMatch(member.Name.Identifier.ValueText, CollectionWrite) && !IsFence(member));
        var services = source.Root
            .DescendantNodes()
            .OfType<ParameterSyntax>()
            .Where(parameter => IsInjected(parameter) && parameter.Type?.ToString() is { } type &&
                !own.Contains(type) && !Regex.IsMatch(type, AllowedService));
        return writes.Concat<SyntaxNode>(services)
            .Select(node => ArchitectureSources.Describe(
                source,
                node,
                $"'{node}' may change a resource without a command"));
    }

    /// <summary>
    ///     A constructor parameter of a class, a parameter marked as a service wherever it stands, or a parameter of a
    ///     route lambda that is not a part of the request.
    /// </summary>
    private static bool IsInjected(ParameterSyntax parameter)
    {
        var attributes = parameter.AttributeLists
            .SelectMany(list => list.Attributes)
            .Select(attribute => attribute.Name.ToString())
            .ToArray();
        return parameter.Parent?.Parent is ClassDeclarationSyntax or ConstructorDeclarationSyntax ||
            attributes.Any(name => name is "FromServices" or "FromKeyedServices") || (IsOfRoute(parameter) &&
                parameter.Type?.ToString() != "CancellationToken" && !attributes.Any(name =>
                    name is "AsParameters" || name.StartsWith("From", StringComparison.Ordinal)));
    }

    private static bool IsOfRoute(ParameterSyntax parameter) =>
        parameter.Parent?.Parent is ParenthesizedLambdaExpressionSyntax
        {
            Parent: ArgumentSyntax
            {
                Parent: ArgumentListSyntax
                {
                    Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax called },
                },
            },
        } && Regex.IsMatch(called.Name.Identifier.ValueText, "^Map(Get|Post|Put|Patch|Delete|Methods)$");

    private static bool IsFence(SyntaxNode node) => node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } method &&
        method.Identifier.ValueText.StartsWith("Fence", StringComparison.Ordinal);
}
