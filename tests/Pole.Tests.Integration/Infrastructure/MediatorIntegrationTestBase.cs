// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.ASP.Helpers;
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
    /// <param name="user">Whom the scope acts for. Without a user, only an operation without an actor can run.</param>
    protected IMediator OtherCaller(CurrentUser? user = null)
    {
        var scope = _serviceProvider!.CreateScope();
        _callerScopes.Add(scope);
        if (user is not null)
            scope.ServiceProvider.ActAs(user);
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

    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }
}

public abstract class IsolatedMediatorIntegrationTestBase(
    MongoReplicaSetFixture fixture,
    IntegrationSchemaProfile schemaProfile = IntegrationSchemaProfile.Full
) : MediatorIntegrationTestBase(fixture, true, schemaProfile), IIsolatedIntegrationTest;
