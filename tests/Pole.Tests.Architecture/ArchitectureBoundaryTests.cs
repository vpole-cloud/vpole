// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Pole.ArchitectureAnalyzers;
using Xunit;

namespace Pole.Tests.Architecture;

public sealed class ArchitectureBoundaryTests
{
    private static readonly string[] LegacyMongoContextSymbols =
    [
        "IMongoDbContext",
        "IEventDbContext",
        "MongoDbContext",
        "StoreEventAsync",
        "ClientSessionHandleExtensions",
    ];

    private static readonly string[] LegacyResultCompatibilitySymbols =
    [
        "IMediatorHandler",
        "LegacyResultRejected",
        "RunMongoTransaction",
        "ISuccess",
        "IFailure",
    ];

    private static readonly string[] RawMongoQuerySymbols =
    [
        "IMongoCollection",
        "IAsyncCursor",
        "IFindFluent",
        "FilterDefinition",
        "UpdateDefinition",
        "Builders",
    ];

    private static readonly string[] ServerFeatureImplementationSymbols =
    [
        "PostgresSettings",
        "QuotaSettings",
        "OutboxProcessorJob",
        "SourceBuildQueueRecoveryJob",
        "RuntimeCellRecoveryJob",
        "ResourceDeploymentRecoveryJob",
        "RegistryProvisioningCleanupService",
        "RedisQuotaProfile",
        "FunctionAppQuotaProfile",
        "WebServiceQuotaProfile",
        "PostgresQuotaProfile",
    ];

    private static readonly string[] FeatureRegistrationMethods =
    [
        "AddOutboxFeature",
        "AddResourceGroupsFeature",
        "AddFunctionAppsFeature",
        "AddFunctionRuntimeFeature",
        "AddResourceDeploymentsFeature",
        "AddTenantsFeature",
        "AddDomainsFeature",
        "AddComputeProfilesFeature",
        "AddStorageProfilesFeature",
        "AddRedisServicesFeature",
        "AddPostgresFeature",
        "AddWebServicesFeature",
        "AddQuotasFeature",
        "AddPrivateAccessFeature",
        "AddDeploymentTargetsFeature",
        "AddSearchFeature",
        "AddGitProvidersFeature",
        "AddContainerRegistriesFeature",
        "AddSourceBuildsFeature",
        "AddUsersFeature",
    ];

    [Fact]
    public void PrivateAccessPersistedDomainModels_DeclareFactories()
    {
        var sources = ArchitectureSources.ProductionCSharp()
            .Where(source => source.RelativePath.StartsWith(
                "src/features/PrivateAccess/PrivateAccess.Domain/",
                StringComparison.Ordinal))
            .ToArray();
        var factories = sources.SelectMany(source => source.Root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            .ToDictionary(factory => factory.Identifier.ValueText, StringComparer.Ordinal);
        var violations = sources.SelectMany(source =>
                source.Root
                    .DescendantNodes()
                    .OfType<RecordDeclarationSyntax>()
                    .Where(record => record.ParameterList?.Parameters.Any(parameter =>
                        parameter.AttributeLists
                            .SelectMany(list => list.Attributes)
                            .Any(attribute => attribute.Name.ToString() == "BsonId")) == true)
                    .Where(record => !factories.TryGetValue(record.Identifier.ValueText + "Factory", out var factory) ||
                        !factory.Members
                            .OfType<MethodDeclarationSyntax>()
                            .Any(method => method.Identifier.ValueText == "Create" &&
                                method.ReturnType.ToString() == record.Identifier.ValueText &&
                                method.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.PublicKeyword)) &&
                                method.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.StaticKeyword))))
                    .Select(record => ArchitectureSources.Describe(
                        source,
                        record,
                        $"persisted domain model '{record.Identifier.ValueText}' requires a factory")))
            .ToArray();

        AssertNoViolations(violations);
    }

    [Fact]
    public void ProductionSources_DoNotReferenceRemovedMongoContexts()
    {
        var csharpViolations = ArchitectureSources.ProductionCSharp()
            .SelectMany(source =>
                source.Root
                    .DescendantNodes()
                    .OfType<SimpleNameSyntax>()
                    .Where(name => LegacyMongoContextSymbols.Contains(name.Identifier.ValueText))
                    .Select(name => ArchitectureSources.Describe(
                        source,
                        name,
                        $"removed persistence symbol '{name.Identifier.ValueText}' is forbidden")))
            .ToArray();
        var fsharpViolations = FindFSharpSymbols(
            ArchitectureSources.ProductionFSharp(),
            LegacyMongoContextSymbols,
            symbol => $"removed persistence symbol '{symbol}' is forbidden");

        AssertNoViolations(csharpViolations.Concat(fsharpViolations).ToArray());
    }

    [Fact]
    public void RepositorySources_DoNotReferenceRemovedResultCompatibilityApis()
    {
        var symbolViolations = ArchitectureSources.RepositoryCSharp()
            .SelectMany(source =>
                source.Root
                    .DescendantNodes()
                    .OfType<SimpleNameSyntax>()
                    .Where(name => LegacyResultCompatibilitySymbols.Contains(name.Identifier.ValueText))
                    .Select(name => ArchitectureSources.Describe(
                        source,
                        name,
                        $"removed Result compatibility symbol '{name.Identifier.ValueText}' is forbidden")));
        var genericResultViolations = ArchitectureSources.RepositoryCSharp()
            .SelectMany(source =>
                source.Root
                    .DescendantNodes()
                    .OfType<GenericNameSyntax>()
                    .Where(name => name.Identifier.ValueText is "Result" or "Ok" or "Err")
                    .Select(name => ArchitectureSources.Describe(
                        source,
                        name,
                        "generic Result, Ok and Err are forbidden; use a closed outcome union")));

        var fsharpSymbolViolations = FindFSharpSymbols(
            ArchitectureSources.RepositoryFSharp(),
            LegacyResultCompatibilitySymbols,
            symbol => $"removed Result compatibility symbol '{symbol}' is forbidden");
        var fsharpSingleGenericResultViolations = ArchitectureSources.RepositoryFSharp()
            .SelectMany(source => source.Lines
                .Where(line => Regex.IsMatch(
                    line.Text,
                    @"\bResult\s*<\s*[^,>\r\n]+\s*>",
                    RegexOptions.CultureInvariant))
                .Select(line => ArchitectureSources.Describe(
                    source,
                    line.Number,
                    "legacy Result<T> is forbidden; use a closed outcome union")));

        AssertNoViolations(
            symbolViolations.Concat(genericResultViolations)
                .Concat(fsharpSymbolViolations)
                .Concat(fsharpSingleGenericResultViolations)
                .ToArray());
    }

    [Fact]
    public void FSharpEntryPoints_DoNotUseRawMongoQueryApis()
    {
        var violations = ArchitectureSources.ProductionFSharp()
            .Where(source => MongoApplicationPaths.Classify(source.RelativePath) == MongoApplicationPath.EntryPoint)
            .SelectMany(source => FindFSharpSymbols(
                [source],
                RawMongoQuerySymbols,
                symbol => $"raw Mongo query symbol '{symbol}' cannot be used in Endpoints, Consumers or Jobs"))
            .ToArray();

        AssertNoViolations(violations);
    }

    [Theory]
    [InlineData("Endpoints/Example.cs")]
    [InlineData("Endpoints/Mongo/Example.cs")]
    [InlineData("Consumers/Example.cs")]
    [InlineData("Jobs/Example.cs")]
    [InlineData("Runs/Consumers/Example.cs")]
    [InlineData("Lifecycle/Jobs/Example.cs")]
    [InlineData("Mongo/Endpoints/Example.cs")]
    public async Task MongoApplicationBoundaryAnalyzer_RejectsRawMongoQueryTypesInEntryPoints(string path)
    {
        var diagnostics = await AnalyzeAsync(
            """
            using MongoDB.Driver;

            public sealed class Example(IMongoCollection<string> collection)
            {
                public FilterDefinition<string> FindAll() => Builders<string>.Filter.Empty;
            }
            """,
            $"/src/features/Example/Example.Application/{path}");

        Assert.Equal(
            3,
            diagnostics.Count(diagnostic => diagnostic.Id == MongoApplicationBoundaryAnalyzer.DiagnosticId));
    }

    [Fact]
    public void MediatorEndpointHandlers_UseClosedOutcomeTypes()
    {
        var csharpViolations = ArchitectureSources.ProductionCSharp()
            .Where(source => source.RelativePath.Contains(".Application/Endpoints/", StringComparison.Ordinal))
            .SelectMany(source =>
                source.Root
                    .DescendantNodes()
                    .OfType<GenericNameSyntax>()
                    .Where(name => name.Identifier.ValueText == "IMediatorOutcomeHandler")
                    .Select(name => (Handler: name, Outcome: name.TypeArgumentList.Arguments.Last()))
                    .Where(item => !GetTypeName(item.Outcome).EndsWith("Outcome", StringComparison.Ordinal))
                    .Select(name => ArchitectureSources.Describe(
                        source,
                        name.Handler,
                        $"mediator endpoint handler outcome '{GetTypeName(name.Outcome)}' must be a closed *Outcome type")));
        var fsharpViolations = ArchitectureSources.ProductionFSharp()
            .Where(source => source.RelativePath.Contains(".Application/Endpoints/", StringComparison.Ordinal))
            .SelectMany(source => source.Lines
                .Select(line => (Line: line,
                    Match: Regex.Match(
                        line.Text,
                        @"\bIMediatorOutcomeHandler\s*<[^,]+,\s*([A-Za-z0-9_.']+)\s*>",
                        RegexOptions.CultureInvariant)))
                .Where(item => item.Match.Success &&
                    !item.Match.Groups[1].Value.EndsWith("Outcome", StringComparison.Ordinal))
                .Select(item => ArchitectureSources.Describe(
                    source,
                    item.Line.Number,
                    $"mediator endpoint handler outcome '{item.Match.Groups[1].Value}' must be a closed *Outcome type")));

        AssertNoViolations(csharpViolations.Concat(fsharpViolations).ToArray());
    }

    [Theory]
    [InlineData("Runs/RunStore.cs")]
    [InlineData("Inventory/RepositoryInventory.cs")]
    [InlineData("ExampleFilters.cs")]
    [InlineData("Mongo/ExampleFilters.cs")]
    [InlineData("Runs/Mongo/RunStore.cs")]
    [InlineData("Persistence/ExampleFilters.cs")]
    public async Task MongoApplicationBoundaryAnalyzer_AllowsWorkflowImplementations(string path)
    {
        var diagnostics = await AnalyzeAsync(
            """
            using MongoDB.Driver;

            public sealed class Example(IMongoCollection<string> collection)
            {
                public FilterDefinition<string> FindAll() => Builders<string>.Filter.Empty;
            }
            """,
            $"/src/features/Example/Example.Application/{path}");

        Assert.DoesNotContain(
            diagnostics,
            diagnostic => diagnostic.Id == MongoApplicationBoundaryAnalyzer.DiagnosticId);
    }

    [Theory]
    [InlineData("/src/features/Example/Example.Migrations/ExampleMigration.cs", false)]
    [InlineData("/src/features/Example/Example.Application/Migrations/ExampleMigration.cs", false)]
    [InlineData("/src/features/Example/Example.Application/Endpoints/Migrations/Example.cs", true)]
    public async Task MongoApplicationBoundaryAnalyzer_RecognizesTheSeparateMigrationProjectRole(
        string path,
        bool rejected)
    {
        var diagnostics = await AnalyzeAsync(
            """
            using MongoDB.Driver;
            public sealed class Example(IMongoCollection<string> collection)
            {
                public FilterDefinition<string> All() => Builders<string>.Filter.Empty;
            }
            """,
            path);
        Assert.Equal(
            rejected,
            diagnostics.Any(diagnostic => diagnostic.Id == MongoApplicationBoundaryAnalyzer.DiagnosticId));
    }

    [Theory]
    [InlineData("ClaimQueuedSourceBuildJob.cs")]
    [InlineData("CompleteSourceBuildJobOnDeployment.cs")]
    [InlineData("LoadSourceBuildJob.cs")]
    [InlineData("LoadSourceBuildJobPage.cs")]
    [InlineData("LoadStaleQueuedSourceBuildJobs.cs")]
    [InlineData("QueueSourceBuildJob.cs")]
    [InlineData("SourceBuildExecutionLease.cs")]
    [InlineData("SourceBuildPromotion.cs")]
    [InlineData("TryPersistSourceBuildJob.cs")]
    [InlineData("NewJob.cs")]
    public async Task MongoApplicationBoundaryAnalyzer_RejectsSourceBuildJobsWithoutLegacyAllowances(string name)
    {
        var diagnostics = await AnalyzeAsync(
            """
            using MongoDB.Driver;
            public sealed class Example(IMongoCollection<string> collection)
            {
                public FilterDefinition<string> All() => Builders<string>.Filter.Empty;
            }
            """,
            $"src/features/SourceBuilds/SourceBuilds.Application/Persistence/Jobs/{name}");
        Assert.Equal(
            3,
            diagnostics.Count(diagnostic => diagnostic.Id == MongoApplicationBoundaryAnalyzer.DiagnosticId));
    }

    [Fact]
    public void RuntimeMongoFilters_AreDefinedByNamedFilterHelpers()
    {
        var violations = ArchitectureSources.RuntimeApplicationCSharp()
            .SelectMany(source =>
                source.Root
                    .DescendantNodes()
                    .OfType<MemberAccessExpressionSyntax>()
                    .Where(IsMongoFilterBuilder)
                    .Where(filter => !filter.AncestorsAndSelf()
                        .OfType<ClassDeclarationSyntax>()
                        .Any(@class => @class.Identifier.ValueText.EndsWith("Filters", StringComparison.Ordinal)))
                    .Select(filter => ArchitectureSources.Describe(
                        source,
                        filter,
                        "Mongo filter must be defined in a named *Filters helper")))
            .ToArray();

        var fsharpViolations = ArchitectureSources.RuntimeApplicationFSharp()
            .Where(source => !Path.GetFileNameWithoutExtension(source.RelativePath)
                .EndsWith("Filters", StringComparison.Ordinal))
            .SelectMany(source => source.Lines
                .Where(line => Regex.IsMatch(
                    line.Text,
                    @"\bBuilders\s*<[^>]+>\s*\.\s*Filter\b",
                    RegexOptions.CultureInvariant))
                .Select(line => ArchitectureSources.Describe(
                    source,
                    line.Number,
                    "Mongo filter must be defined in a named *Filters helper")));

        AssertNoViolations(violations.Concat(fsharpViolations).ToArray());
    }

    [Fact]
    public void LiteralMigrationIds_AreUniqueWithinEachFeature()
    {
        var identities = ArchitectureSources.ProductionCSharp()
            .Where(source => source.RelativePath.StartsWith("src/features/", StringComparison.Ordinal) &&
                source.RelativePath.Contains(".Migrations/", StringComparison.Ordinal))
            .SelectMany(source => source.Root
                .DescendantNodes()
                .OfType<ClassDeclarationSyntax>()
                .Where(type => type.BaseList?.Types.Any(item => GetTypeName(item.Type) == "IMigration") == true)
                .SelectMany(type => type.Members
                    .OfType<PropertyDeclarationSyntax>()
                    .Where(property => property.Identifier.ValueText == "Id")
                    .SelectMany(property => property.DescendantNodes()
                        .OfType<LiteralExpressionSyntax>()
                        .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression) &&
                            Regex.IsMatch(literal.Token.ValueText, "^[0-9a-fA-F]{24}$"))
                        .Select(literal => new
                        {
                            Feature = source.RelativePath.Split('/')[2],
                            Id = literal.Token.ValueText.ToLowerInvariant(),
                            Location = ArchitectureSources.Describe(source, literal, "Migration ID"),
                        }))))
            .ToArray();

        // Different provider namespaces may deliberately scope the same ObjectId.
        // Within one feature, a copied migration must always have a distinct ID.
        var fsharpIdentities = ArchitectureSources.ProductionFSharp()
            .Where(source => source.RelativePath.Contains(".Migrations/", StringComparison.Ordinal))
            .SelectMany(source => Regex.Matches(source.Text, "ObjectId\\(\"([0-9a-fA-F]{24})\"\\)")
                .Select(match => new
                {
                    Feature = source.RelativePath.Split('/')[2],
                    Id = match.Groups[1].Value.ToLowerInvariant(),
                    Location = source.RelativePath,
                }));
        var duplicates = identities.Concat(fsharpIdentities)
            .GroupBy(item => (item.Feature, item.Id))
            .Where(group => group.Count() > 1)
            .Select(group => $"Duplicate migration ID {group.Key.Id} in {group.Key.Feature}: " +
                string.Join(", ", group.Select(item => item.Location)))
            .ToArray();
        AssertNoViolations(duplicates);
    }

    [Fact]
    public void ServerComposition_TrustsForwardedAddressesOnlyAfterTheFunctionGatewayBranch()
    {
        var program = ArchitectureSources.ServerProgram();
        var invocations = program.Root.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        var gateway = Assert.Single(
            invocations,
            invocation => GetInvokedMethodName(invocation) == "MapWhen" && invocation.ToString()
                .Contains("FunctionGatewayEndpointMapping", StringComparison.Ordinal));
        var trustedProxies = Assert.Single(
            invocations,
            invocation => GetInvokedMethodName(invocation) == "UseTrustedProxies");

        // The Function gateway forwards X-Forwarded-* to functions itself and must see the raw connection.
        Assert.True(
            trustedProxies.SpanStart > gateway.Span.End,
            $"{program.RelativePath}: UseTrustedProxies must follow the Function gateway MapWhen branch");
    }

    [Fact]
    public void ServerComposition_UsesFeatureRegistrationEntryPoints()
    {
        var program = ArchitectureSources.ServerProgram();
        Assert.Contains(
            program.Root.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            invocation => GetInvokedMethodName(invocation) == "AddPolePlatform");
        var hosting = CSharpSyntaxTree.ParseText(
            File.ReadAllText(
                Path.Combine(ArchitectureSources.RepositoryRoot, "src/api/Pole.Platform.Hosting/PolePlatform.cs")));
        // Composition may be split across Pole.Server files (for example Extensions/ServiceFeatures.cs).
        var invokedMethods = ArchitectureSources.ServerCSharp()
            .SelectMany(source => source.Root.DescendantNodes())
            .Concat(hosting.GetRoot().DescendantNodes())
            .OfType<InvocationExpressionSyntax>()
            .Select(GetInvokedMethodName)
            .Where(name => name is not null)
            .Select(name => name!)
            .ToHashSet(StringComparer.Ordinal);

        var missingEntryPoints = FeatureRegistrationMethods.Where(method => !invokedMethods.Contains(method))
            .Select(method => $"{program.RelativePath}: feature registration '{method}' is not composed by Pole.Server")
            .ToArray();

        AssertNoViolations(missingEntryPoints);

        var mongoImplementationReferences = program.Root
            .DescendantNodes()
            .OfType<SimpleNameSyntax>()
            .Where(name => name.Identifier.ValueText.StartsWith("Mongo", StringComparison.Ordinal))
            .Select(name => ArchitectureSources.Describe(
                program,
                name,
                "Pole.Server must not reference a feature Mongo implementation directly"))
            .ToArray();

        AssertNoViolations(mongoImplementationReferences);
    }

    [Fact]
    public void ServerComposition_DoesNotOwnFeatureImplementationDetails()
    {
        var sources = ArchitectureSources.ServerCSharp().ToArray();
        var symbolViolations = sources.SelectMany(source =>
            source.Root
                .DescendantNodes()
                .OfType<SimpleNameSyntax>()
                .Where(name => ServerFeatureImplementationSymbols.Contains(
                    name.Identifier.ValueText,
                    StringComparer.Ordinal))
                .Select(name => ArchitectureSources.Describe(
                    source,
                    name,
                    $"feature implementation symbol '{name.Identifier.ValueText}' belongs in its feature registration")));
        var recurringJobViolations = sources.SelectMany(source =>
            source.Root
                .DescendantNodes()
                .OfType<SimpleNameSyntax>()
                .Where(name => name.Identifier.ValueText == "RecurringJob")
                .Select(name => ArchitectureSources.Describe(
                    source,
                    name,
                    "feature recurring jobs must be scheduled by their owning feature")));

        AssertNoViolations(symbolViolations.Concat(recurringJobViolations).ToArray());
    }

    private static bool IsMongoFilterBuilder(MemberAccessExpressionSyntax memberAccess) =>
        memberAccess.Name.Identifier.ValueText == "Filter" && memberAccess.Expression
            .DescendantNodesAndSelf()
            .OfType<SimpleNameSyntax>()
            .Any(name => name.Identifier.ValueText == "Builders");

    private static string? GetInvokedMethodName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax { Name: SimpleNameSyntax name } => name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null,
    };

    private static string GetTypeName(TypeSyntax type) => type switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        QualifiedNameSyntax qualified => GetTypeName(qualified.Right),
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        _ => type.ToString(),
    };

    private static async Task<IReadOnlyCollection<Diagnostic>> AnalyzeAsync(string source, string filePath)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, path: filePath);
        var compilation = CSharpCompilation.Create("ArchitectureAnalyzerTests", [syntaxTree]);
        var compilationWithAnalyzers = compilation.WithAnalyzers([new MongoApplicationBoundaryAnalyzer()]);

        return await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync();
    }

    private static IEnumerable<string> FindFSharpSymbols(
        IEnumerable<ArchitectureTextSource> sources,
        IEnumerable<string> symbols,
        Func<string, string> message)
    {
        var symbolPatterns = symbols.Select(symbol => (Symbol: symbol,
                Pattern: new Regex($@"\b{Regex.Escape(symbol)}\b", RegexOptions.CultureInvariant)))
            .ToArray();

        return sources.SelectMany(source => source.Lines.SelectMany(line =>
            symbolPatterns.Where(item => item.Pattern.IsMatch(line.Text))
                .Select(item => ArchitectureSources.Describe(source, line.Number, message(item.Symbol)))));
    }

    private static void AssertNoViolations(IReadOnlyCollection<string> violations) => Assert.True(
        violations.Count == 0,
        $"Architecture boundary violations:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
}
