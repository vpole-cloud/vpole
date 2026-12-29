// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Actors;
using Pole.Mediator;
using Pole.Testing;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

public abstract class MediatorIntegrationTestBase : IAsyncLifetime
{
    private readonly bool _isolatedDatabase;
    private readonly List<IServiceScope> _callerScopes = [];
    private IServiceScope? _scope;
    private ServiceProvider? _serviceProvider;

    protected MediatorIntegrationTestBase(MongoReplicaSetFixture fixture) : this(fixture, false)
    {
    }

    protected MediatorIntegrationTestBase(
        MongoReplicaSetFixture fixture,
        bool isolatedDatabase,
        IntegrationSchemaProfile schemaProfile = IntegrationSchemaProfile.Full)
    {
        if (!isolatedDatabase && schemaProfile != IntegrationSchemaProfile.Full)
            throw new ArgumentException(
                "Shared tenant databases require the Full schema profile.",
                nameof(schemaProfile));
        _isolatedDatabase = isolatedDatabase;
        Fixture = isolatedDatabase ? fixture.CreateDatabase(schemaProfile) : fixture.SharedDatabase;
        TestScope = IntegrationTestScope.Create(Fixture);
        Data = new IntegrationTestData(TestScope);
        Timings = new TestTimings(GetType());
    }

    protected TestDatabaseScope Fixture { get; }
    protected IntegrationTestScope TestScope { get; }
    protected IntegrationTestData Data { get; }
    protected TestTimings Timings { get; }
    protected MongoTestStore DbContext => Fixture.DbContext;
    protected IMediator Mediator => _scope!.ServiceProvider.GetRequiredService<IMediator>();
    protected IServiceProvider Services => _scope!.ServiceProvider;

    /// <summary>
    ///     A Mediator in a new service scope: a separate caller whose active tenant is resolved from its first
    ///     request. Use it for a request that targets another tenant than the test's own scope.
    /// </summary>
    protected IMediator OtherCaller()
    {
        var scope = _serviceProvider!.CreateScope();
        _callerScopes.Add(scope);
        return scope.ServiceProvider.GetRequiredService<IMediator>();
    }

    public virtual async Task InitializeAsync()
    {
        using (Timings.Measure("database.prepare"))
        {
            await Fixture.PrepareAsync();
        }

        using (Timings.Measure("seed.base"))
        {
            await TestScope.SeedAsync();
        }

        _serviceProvider = TestServiceProviderFactory.Create(Fixture, ConfigureServices, Timings, TestScope);
        using (Timings.Measure("mediator.scope.create"))
        {
            _scope = _serviceProvider.CreateScope();
        }
    }

    public virtual async Task DisposeAsync()
    {
        try
        {
            using (Timings.Measure("mediator.scope.dispose"))
            {
                foreach (var callerScope in _callerScopes)
                    callerScope.Dispose();
                _scope?.Dispose();
            }
        }
        finally
        {
            try
            {
                using (Timings.Measure("mediator.provider.dispose"))
                {
                    if (_serviceProvider is not null)
                        await _serviceProvider.DisposeAsync();
                }
            }
            finally
            {
                if (_isolatedDatabase)
                    using (Timings.Measure("database.dispose"))
                    {
                        await Fixture.DisposeAsync();
                    }
            }
        }
    }

    /// <summary>Makes the test's own scope act for its user, as the middleware does for a request.</summary>
    protected void ActAsUser() => Services.GetRequiredService<ActorContext>()
        .Establish(new UserActor(Data.User.UserId, Data.User.Email, IsPlatformAdministrator: false));

    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }
}

public abstract class IsolatedMediatorIntegrationTestBase(
    MongoReplicaSetFixture fixture,
    IntegrationSchemaProfile schemaProfile = IntegrationSchemaProfile.Full
) : MediatorIntegrationTestBase(fixture, true, schemaProfile), IIsolatedIntegrationTest;
