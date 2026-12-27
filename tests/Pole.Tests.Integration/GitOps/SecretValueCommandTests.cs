// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Pole.Actors;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Secrets.Application;
using Pole.Features.Secrets.Application.Commands;
using Pole.Features.Secrets.Application.Endpoints;
using Pole.Features.Secrets.Application.Values;
using Pole.Features.Secrets.Domain;
using Pole.Mediator;
using Pole.Multitenancy;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>Only a user supplies the values of a Secret, and nothing but the encrypted version ever holds them.</summary>
[Collection(IntegrationTestCollection.Global4)]
public sealed class SecretValueCommandTests(
    MongoReplicaSetFixture fixture
) : SecretCommandTestBase(fixture)
{
    private const string Marker = "value-that-must-stay-private";

    private readonly CapturedLogs _logs = new();
    private readonly GitSends _git = new();
    private bool _failStoring;

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton(_git);
        services.AddScoped(typeof(IPipelineBehavior<,>), typeof(GitSendsBehavior<,>));
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        var store = services.Last(item => item.ServiceType == typeof(StoreSecretChange)).ImplementationFactory!;
        services.Replace(
            ServiceDescriptor.Scoped<StoreSecretChange>(provider => (
                    session, secret,
                    change, token) =>
                _failStoring
                    ? throw new InjectedOutboxFailure()
                    : ((StoreSecretChange)store(provider))(session, secret, change, token)));
    }

    [Fact]
    public async Task Values_of_a_declared_secret_must_have_exactly_its_keys()
    {
        await ApplyAsync(Declaration());

        foreach (var values in new[] { Values(("OTHER", Marker)), Values((Key, Marker), ("OTHER", Marker)) })
            Assert.IsType<SecretDeclaredKeysRequired>(Refused(await SendAsync(await SupplyingAsync(Declared, values))));
        Saved(await SendAsync(await SupplyingAsync(Declared, Values((Key, Marker)))));

        var secret = await SecretAsync(Declared);
        Assert.Equal(Secret.FirstValueVersion, secret.CurrentVersion);
        Assert.True(secret.HasValue(Key));
        await ApplyAsync(Declaration(), "after-values");
        Assert.Equal(secret.Revision, (await SecretAsync(Declared)).Revision);
    }

    [Fact]
    public async Task Values_of_an_own_secret_replace_its_keys_except_one_that_a_binding_maps()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation(values: Values((Key, Marker)))));
        Saved(await SendAsync(await SupplyingAsync(Requested, Values((Key, Marker), ("USER", Marker)))));
        Assert.Equal([Key, "USER"], (await SecretAsync(Requested)).KeyNames.ToArray());

        Saved(await SendAsync(Binding() with { KeyMappings = Binding().KeyMappings.Add(Key, "TOKEN") }));
        var refused = Assert.IsType<SecretKeysInUse>(
            Refused(await SendAsync(await SupplyingAsync(Requested, Values(("USER", Marker))))));
        Assert.Equal([new SecretKeyUse(Key, BindingOf(Requested))], refused.Uses.ToArray());

        Saved(await SendAsync(await SupplyingAsync(Requested, Values((Key, Marker)))));
        var secret = await SecretAsync(Requested);
        Assert.Equal([Key], secret.KeyNames.ToArray());
        Assert.Equal(3, secret.CurrentVersion);
        Assert.Equal(
            3,
            await Fixture.Database
                .GetCollection<SecretVersion>("SecretVersions")
                .CountDocumentsAsync(item => item.SecretId == secret.Id));
    }

    /// <summary>Two rotations from one version: the second one would silently replace values that its user never saw.</summary>
    [Fact]
    public async Task Two_users_who_replace_one_version_store_their_values_once()
    {
        await ApplyAsync(ConsumerManifests());
        Saved(await SendAsync(Creation(values: Values((Key, Marker)))));
        var supply = await SupplyingAsync(Requested, Values((Key, Marker)));

        var results = await Task.WhenAll(SendAsync(supply), SendAsync(supply with { }));

        Assert.Single(results, result => result.Value is SecretCommandOutcome { Value: SecretSaved });
        Assert.Equal(
            new SecretRevisionChanged((await SecretAsync(Requested)).Id),
            Refused(Assert.Single(results, result => result.Value is not SecretCommandOutcome { Value: SecretSaved })));
        Assert.Equal(2, (await SecretAsync(Requested)).CurrentVersion);
    }

    /// <summary>The Git actor of a real operation sends the values, and the production pipeline refuses it.</summary>
    [Fact]
    public async Task Git_cannot_supply_values()
    {
        await ApplyAsync(Declaration());
        var supply = await SupplyingAsync(Declared, Values((Key, Marker)));
        _git.During = request => request is ConfigureSecret ? supply : null;

        await ApplyAsync([.. ConsumerManifests(), SecretManifest(purpose: "changed"), BindingManifest()], "changed");

        Assert.IsType<UserActorRequired>(Rejection(Assert.Single(_git.Results)));
        Assert.Equal("changed", (await SecretAsync(Declared)).Purpose);
        Assert.Equal(Secret.MetadataOnlyVersion, (await SecretAsync(Declared)).CurrentVersion);
        Assert.IsType<UserActorRequired>(Rejection(await SendAsync(supply, new Automation())));
        var group = await DbContext.ResourceGroups.Find(item => item.Name == Group).SingleAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(
            Creation(values: Values((Key, Marker))) with
            {
                Accepted = new AcceptedSecretCreation(Id(), group.Id, group.DefaultIsolationScopeId),
            },
            new Automation()));
        Assert.Equal(0, await Secrets.CountDocumentsAsync(item => item.Name == Requested));
        await AssertNoValueAsync([]);
    }

    /// <summary>Every path that takes a value, whether it succeeds, is refused or breaks after the encryption.</summary>
    [Fact]
    public async Task No_result_document_or_log_contains_a_value()
    {
        await ApplyAsync(Declaration());
        List<object?> results = [];

        // Stored.
        results.Add(Saved(await SendAsync(Creation(values: Values((Key, Marker))))));
        results.Add(Saved(await SendAsync(Binding() with { KeyMappings = Binding().KeyMappings.Add(Key, "TOKEN") })));
        foreach (var name in new[] { Requested, Declared })
            results.Add(Saved(await SendAsync(await SupplyingAsync(name, Values((Key, Marker))))));

        // Refused before and after the encryption.
        var supply = await SupplyingAsync(Requested, Values((Key, Marker)));
        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     Creation(values: Values((Key, Marker))),
                     Creation("invalid", Values(($"{Marker} is no key", Marker))),
                     Creation("mismatch", Values(("OTHER", Marker))),
                     Creation("no-scope", Values((Key, Marker))) with { IsolationScope = "missing" },
                     Creation("no-group", Values((Key, Marker))) with { ResourceGroup = "missing" },
                     supply with { Values = Values(("OTHER", Marker)) },
                     supply with { Values = Values((Key, Marker + new string('x', SecretValues.MaximumTotalBytes))) },
                     supply with { Name = "missing" },
                     supply with { ExpectedVersions = [new ResourceVersion(Id(), 1)] },
                     await SupplyingAsync(Declared, Values(("OTHER", Marker))),
                 })
        {
            var result = await SendAsync(command);
            Assert.False(result.Value is SecretCommandOutcome { Value: SecretSaved });
            results.Add(result.Value);
            results.Add(result.Value is SecretCommandOutcome { Value: SecretCommandError error } ? error.Value : null);
            results.Add(result.Value is PipelineRejected rejected ? rejected.Reason : null);
            if (result.Value is PipelineRejected { Reason: RequestValidationRejected validation })
                results.AddRange(validation.Errors.SelectMany(item => item.Value.Append(item.Key)));
        }

        // Broken after the encryption, when the change is stored.
        _failStoring = true;
        foreach (var command in new IMediatorRequest<SecretCommandOutcome>[]
                 {
                     Creation("broken", Values((Key, Marker))), supply,
                 })
            results.Add((await Assert.ThrowsAsync<InjectedOutboxFailure>(() => SendAsync(command))).ToString());
        _failStoring = false;
        Assert.Equal(0, await Secrets.CountDocumentsAsync(item => item.Name == "broken"));

        // Git plans and applies a change of the Secret that has the value.
        await ApplyAsync(
            [.. ConsumerManifests(), SecretManifest($"{Key}, ADDED", "changed"), BindingManifest()],
            "changed");

        // What a user reads about the consumer of both Secrets.
        var bindings = Assert.IsType<ConsumerSecretBindingPage>(
            Assert.IsType<ListConsumerSecretBindingsOutcome>(
                    (await SendAsync(
                        new ListConsumerSecretBindingsRequest(
                            "pole/web-service",
                            (await Service()).Id,
                            After: null,
                            PageSize: null,
                            Data.TenantId))).Value)
                .Value);
        Assert.Equal(2, bindings.Items.Length);
        results.Add(JsonSerializer.Serialize(bindings));
        await AssertNoValueAsync(results);
    }

    private async Task AssertNoValueAsync(IEnumerable<object?> results)
    {
        string[] forms = [Marker, Convert.ToBase64String(Encoding.UTF8.GetBytes(Marker))];
        var texts = results.Where(item => item is not null)
            .Select(item => (Source: item!.GetType().Name, Text: item.ToString()!))
            .Concat(_logs.Lines.Select(line => (Source: "log", Text: line)))
            .ToList();
        foreach (var collection in await (await Fixture.Database.ListCollectionNamesAsync()).ToListAsync())
        foreach (var document in await Fixture.Database
                     .GetCollection<BsonDocument>(collection)
                     .Find(FilterDefinition<BsonDocument>.Empty)
                     .ToListAsync())
            texts.Add((collection, document.ToJson()));

        // The search reaches the logs and the documents of every writer.
        foreach (var source in new[]
                 {
                     "log", "Secrets", "OutboxMessages", "TenantAuditRecords", "GitOperationReceipts",
                 })
            Assert.Contains(texts, item => item.Source == source);
        Assert.All(
            texts,
            item => Assert.All(
                forms,
                form => Assert.False(
                    item.Text.Contains(form, StringComparison.OrdinalIgnoreCase),
                    $"{item.Source} contains a secret value.")));
    }

    /// <summary>Sends another command in the scope, and so with the actor, of the command that Git sends.</summary>
    private sealed class GitSends
    {
        public Func<object, SupplySecretValues?>? During { get; set; }

        public List<MediatorResult<SecretCommandOutcome>> Results { get; } = [];
    }

    private sealed class GitSendsBehavior<TRequest, TResponse>(
        GitSends sends,
        IServiceProvider services
    ) : IPipelineBehavior<TRequest, TResponse>
        where TRequest : IMediatorRequest<TResponse>
        where TResponse : notnull
    {
        public async Task<MediatorResult<TResponse>> Handle(
            TRequest request,
            RequestHandlerDelegate<TResponse> next,
            CancellationToken cancellationToken)
        {
            if (sends.During?.Invoke(request) is { } command)
                sends.Results.Add(await services.GetRequiredService<IMediator>().Send(command, cancellationToken));
            return await next();
        }
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            Lines.Enqueue($"{state}");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Lines.Enqueue($"{formatter(state, exception)} {exception}");
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
                foreach (var (name, value) in values)
                    Lines.Enqueue($"{name}={value}");
        }

        public void Dispose()
        {
        }
    }
}
