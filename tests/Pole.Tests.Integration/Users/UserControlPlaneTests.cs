// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Pole.Database;
using Pole.Features.Audit.Application;
using Pole.Features.Audit.Domain;
using Pole.Features.Core.Multitenancy;
using Pole.Features.Outbox.Application;
using Pole.Features.Tenants.Application;
using Pole.Features.Tenants.Application.Consumers;
using Pole.Features.Tenants.Application.Tenants;
using Pole.Features.Tenants.Domain;
using Pole.Features.Users.Application;
using Pole.Features.Users.Application.AccountSetup;
using Pole.Features.Users.Application.Common;
using Pole.Features.Users.Application.Endpoints;
using Pole.Features.Users.Application.Identity;
using Pole.Features.Users.Application.Registration;
using Pole.Features.Users.Domain;
using Pole.Features.Users.Events;
using Pole.Observability;
using Pole.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.Users;

[Collection(IntegrationTestCollection.Global4)]
public sealed class UserControlPlaneTests(
    MongoReplicaSetFixture fixture
) : MongoIntegrationTestBase(fixture)
{
    private const string EventCorrelationId = "fedcba9876543210fedcba9876543210";
    private ServiceProvider? _services;

    private IServiceProvider Services =>
        _services ?? throw new InvalidOperationException("User test services are not initialized.");

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        var services = new ServiceCollection();
        services.AddSingleton(Fixture.Client);
        services.AddSingleton(Fixture.Database);
        services.AddSingleton<MongoRunTransaction>();
        services.AddOutboxPersistence();
        services.AddAuditFeature(new ConfigurationBuilder().Build());
        services.AddTenantsFeature();
        services.AddUsersFeature(CreateConfiguration());
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public override Task DisposeAsync()
    {
        _services?.Dispose();
        return base.DisposeAsync();
    }

    [Fact]
    public void FeatureRegistration_ResolvesTheUserCapabilityGraph()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Fixture.Client);
        services.AddSingleton(Fixture.Database);
        services.AddSingleton<MongoRunTransaction>();
        services.AddAuditFeature(new ConfigurationBuilder().Build());
        services.AddOutboxPersistence();
        services.AddUsersFeature(CreateConfiguration());

        Assert.DoesNotContain(
            services,
            descriptor => descriptor.ServiceType.Name.Contains("UserDbContext", StringComparison.Ordinal));

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<EnsureUserEmailAvailable>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PersistCreatedUser>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IIdentityProvider>());
    }

    [Fact]
    public async Task CreateUser_CreatesPoleUserAndIdempotentDefaultTenant()
    {
        var identityProvider = new FakeIdentityProvider("keycloak-user-1");
        using var scope = Services.CreateScope();
        var result = await CreateHandler(scope.ServiceProvider, identityProvider)
            .HandleAsync(
                new CreateUserRequest(
                    new CreateUserRequestBody("New.User@Example.com", "New", "User"),
                    TestAuditActors.CurrentUser));

        var user = result switch
        {
            UserDto createdUser => createdUser,
            UserEmailAlreadyExists => throw new XunitException("Unexpected email conflict."),
            UserIdentityAlreadyExists => throw new XunitException("Unexpected identity conflict."),
            IdentityUserCreationFailed => throw new XunitException("Unexpected identity failure."),
        };
        Assert.Equal("new.user@example.com", user.Email);

        var storedUser = await Fixture.DbContext.Users.Find(stored => stored.Id == "keycloak-user-1").FirstAsync();
        Assert.Equal(1L, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.users/v1/user-created"));
        Assert.Equal(1L, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.users/v1/account-setup-requested"));

        using var consumerScope = Services.CreateScope();
        var consumer = new CreateDefaultTenantOnUserCreatedConsumer(
            consumerScope.ServiceProvider.GetRequiredService<EnsureDefaultTenant>());
        var userCreated = new UserCreatedEvent(
            storedUser.Id,
            storedUser.Email,
            storedUser.FirstName,
            storedUser.LastName,
            storedUser.DefaultTenantId,
            $"{storedUser.Email} personal");
        // The consume filter pushes the event's trace context; a redelivery carries the same one.
        using (TraceContext.Push(TraceContext.Create(correlationId: EventCorrelationId)))
        {
            await consumer.Handle(userCreated);
            await consumer.Handle(userCreated);
        }

        var defaultTenant = await Fixture.DbContext
            .Tenants
            .Find(tenant => tenant.Id == storedUser.DefaultTenantId)
            .FirstAsync();
        Assert.Equal(
            1,
            await Fixture.DbContext.Tenants.CountDocumentsAsync(tenant => tenant.Id == storedUser.DefaultTenantId));
        var owner = Assert.Single(defaultTenant.Members);
        Assert.Equal("keycloak-user-1", owner.UserId);
        Assert.Equal(TenantRole.Owner, owner.Role);
        Assert.True(owner.IsDefault);

        var userRecord = Assert.Single(await Database.PlatformAuditRecordsAsync("pole/user.created"));
        Assert.Equal(new UserAuditActorRecord(TestAuditActors.UserId, null), userRecord.Actor);
        Assert.Equal(
            ("pole/user", "keycloak-user-1", "new.user@example.com"),
            (userRecord.Subjects[0].Type, userRecord.Subjects[0].Id, userRecord.Subjects[0].Name));
        Assert.Equal(
            [
                new AuditChangeRecord("email", new AuditChangeValuesRecord(null, "new.user@example.com")),
                new AuditChangeRecord("firstName", null),
                new AuditChangeRecord("lastName", null),
            ],
            userRecord.Changes);

        var platformTenantRecord = Assert.Single(await Database.PlatformAuditRecordsAsync("pole/tenant.created"));
        var tenantRecord = Assert.Single(
            await Database.AuditRecordsForAsync(storedUser.DefaultTenantId, storedUser.DefaultTenantId));
        var system = new SystemAuditActorRecord("pole/personal-tenants");
        Assert.Equal(system, platformTenantRecord.Actor);
        Assert.Equal(EventCorrelationId, platformTenantRecord.CorrelationId);
        Assert.Equal(EventCorrelationId, tenantRecord.CorrelationId);
        Assert.Equal(system, tenantRecord.Actor);
        Assert.Equal("pole/tenant.created", tenantRecord.ActionId);
        Assert.Equal(AuditRecordVisibility.Administrators, tenantRecord.Visibility);
        Assert.Equal(platformTenantRecord.Changes, tenantRecord.Changes);
        Assert.Equal(
            [owner.Id],
            platformTenantRecord.Subjects.Skip(1).Select(subject => subject.Id));
    }

    [Fact]
    public async Task CreateUser_DeletesTheIdentityUser_WhenPersistenceFailsUnexpectedly()
    {
        var identityProvider = new FakeIdentityProvider("keycloak-user-1");
        using var scope = Services.CreateScope();
        var failure = new InvalidOperationException("The audit store is unavailable.");
        var handler = new CreateUserHandler(
            scope.ServiceProvider.GetRequiredService<EnsureUserEmailAvailable>(),
            (_, _) => throw failure,
            identityProvider,
            NullLogger<CreateUserHandler>.Instance,
            TimeProvider.System);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(
            new CreateUserRequest(
                new CreateUserRequestBody("user@example.com", null, null),
                TestAuditActors.CurrentUser)));

        Assert.Same(failure, thrown);
        Assert.Equal(["keycloak-user-1"], identityProvider.DeletedUserIds);
        Assert.Empty(await Database.PlatformAuditRecordsAsync("pole/user.created"));
    }

    [Fact]
    public async Task CreateUser_KeepsTheIdentityUser_WhenPersistenceThrowsAfterTheCommit()
    {
        var identityProvider = new FakeIdentityProvider("keycloak-user-1");
        using var scope = Services.CreateScope();
        var persist = scope.ServiceProvider.GetRequiredService<PersistCreatedUser>();
        var failure = new OperationCanceledException("The client disconnected during the commit.");
        var handler = new CreateUserHandler(
            scope.ServiceProvider.GetRequiredService<EnsureUserEmailAvailable>(),
            async (request, ct) =>
            {
                await persist(request, ct);
                throw failure;
            },
            identityProvider,
            NullLogger<CreateUserHandler>.Instance,
            TimeProvider.System);

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() => handler.HandleAsync(
            new CreateUserRequest(
                new CreateUserRequestBody("user@example.com", null, null),
                TestAuditActors.CurrentUser)));

        Assert.Same(failure, thrown);
        Assert.Empty(identityProvider.DeletedUserIds);
        Assert.Single(await Database.PlatformAuditRecordsAsync("pole/user.created"));
    }

    [Fact]
    public async Task CreateUser_ReportsThePersistenceFailure_WhenIdentityCleanupFails()
    {
        var identityProvider = new FakeIdentityProvider("keycloak-user-1")
        {
            DeleteError = new HttpRequestException("Keycloak is unreachable."),
        };
        using var scope = Services.CreateScope();
        var failure = new InvalidOperationException("The audit store is unavailable.");
        var handler = new CreateUserHandler(
            scope.ServiceProvider.GetRequiredService<EnsureUserEmailAvailable>(),
            (_, _) => throw failure,
            identityProvider,
            NullLogger<CreateUserHandler>.Instance,
            TimeProvider.System);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(
            new CreateUserRequest(
                new CreateUserRequestBody("user@example.com", null, null),
                TestAuditActors.CurrentUser)));

        Assert.Same(failure, thrown);
        Assert.Equal(["keycloak-user-1"], identityProvider.DeletedUserIds);
    }

    [Fact]
    public async Task CreateUser_IdentityFailureDoesNotCreatePoleRecords()
    {
        var identityProvider = new FakeIdentityProvider("keycloak-user-1")
        {
            CreateError = new IdentityUserCreationFailed(),
        };

        using var scope = Services.CreateScope();
        var result = await CreateHandler(scope.ServiceProvider, identityProvider)
            .HandleAsync(
                new CreateUserRequest(
                    new CreateUserRequestBody("user@example.com", null, null),
                    TestAuditActors.CurrentUser));

        Assert.True(result is IdentityUserCreationFailed);
        Assert.Equal(0, await Fixture.DbContext.Users.CountDocumentsAsync(Builders<PoleUser>.Filter.Empty));
        Assert.Equal(0, await Fixture.DbContext.Tenants.CountDocumentsAsync(Builders<Tenant>.Filter.Empty));
        Assert.Equal(0L, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.users/v1/user-created"));
    }

    [Fact]
    public async Task CreateUser_ExistingEmailDoesNotCreateAnIdentityUser()
    {
        await Fixture.DbContext.Users.InsertOneAsync(
            PoleUserFactory.Create("existing-user", "existing@example.com", null, null, "tenant-1", DateTime.UtcNow));
        var identityProvider = new FakeIdentityProvider("keycloak-user-1");

        using var scope = Services.CreateScope();
        var result = await CreateHandler(scope.ServiceProvider, identityProvider)
            .HandleAsync(
                new CreateUserRequest(
                    new CreateUserRequestBody("Existing@Example.com", null, null),
                    TestAuditActors.CurrentUser));

        Assert.True(result is UserEmailAlreadyExists { Email: "existing@example.com" });
        Assert.Equal(0, identityProvider.CreateCalls);
        Assert.Empty(identityProvider.DeletedUserIds);
    }

    [Fact]
    public async Task CreateUser_MongoConflictAfterIdentityCreateAttemptsCleanup()
    {
        await Fixture.DbContext.Users.InsertOneAsync(
            PoleUserFactory.Create("keycloak-user-1", "existing@example.com", null, null, "tenant-1", DateTime.UtcNow));
        var identityProvider = new FakeIdentityProvider("keycloak-user-1");

        using var scope = Services.CreateScope();
        var result = await CreateHandler(scope.ServiceProvider, identityProvider)
            .HandleAsync(
                new CreateUserRequest(
                    new CreateUserRequestBody("new@example.com", null, null),
                    TestAuditActors.CurrentUser));

        Assert.True(result is UserIdentityAlreadyExists { UserId: "keycloak-user-1" });
        Assert.Equal(["keycloak-user-1"], identityProvider.DeletedUserIds);
        Assert.Equal(1, await Fixture.DbContext.Users.CountDocumentsAsync(Builders<PoleUser>.Filter.Empty));
        Assert.Equal(0L, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.users/v1/user-created"));
    }

    [Fact]
    public async Task PersistCreatedUser_ExistingEmailAbortsWithoutWritingUserOrOutbox()
    {
        await Fixture.DbContext.Users.InsertOneAsync(
            PoleUserFactory.Create("existing-user", "existing@example.com", null, null, "tenant-1", DateTime.UtcNow));
        using var scope = Services.CreateScope();
        var persist = scope.ServiceProvider.GetRequiredService<PersistCreatedUser>();

        var outcome = await persist(
            new PersistCreatedUserRequest(
                PoleUserFactory.Create("new-user", "existing@example.com", null, null, "tenant-2", DateTime.UtcNow),
                "personal",
                TestAuditActors.User));

        Assert.True(
            outcome is CreateUserPersistenceError
            {
                Value: UserEmailAlreadyExists { Email: "existing@example.com" },
            });
        Assert.Equal(1, await Fixture.DbContext.Users.CountDocumentsAsync(Builders<PoleUser>.Filter.Empty));
        Assert.Equal(0L, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.users/v1/user-created"));
    }

    [Fact]
    public async Task PersistCreatedUser_OutboxFailureRollsBackUserAndPropagatesException()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Fixture.Client);
        services.AddSingleton(Fixture.Database);
        services.AddSingleton<MongoRunTransaction>();
        services.AddAuditFeature(new ConfigurationBuilder().Build());
        services.AddUsersFeature(CreateConfiguration());
        var failure = new InvalidOperationException("Injected outbox failure.");
        services.AddSingleton<StoreOutboxWrites>((
            _, _,
            _) => throw failure);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var persist = scope.ServiceProvider.GetRequiredService<PersistCreatedUser>();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => persist(
            new PersistCreatedUserRequest(
                PoleUserFactory.Create("new-user", "new@example.com", null, null, "tenant-1", DateTime.UtcNow),
                "personal",
                TestAuditActors.User)));

        Assert.Same(failure, thrown);
        Assert.Equal(0, await Fixture.DbContext.Users.CountDocumentsAsync(Builders<PoleUser>.Filter.Empty));
        Assert.Equal(0L, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.users/v1/user-created"));
    }

    [Fact]
    public async Task RequestAccountSetup_StoresTheRequestAndItsAuditRecordTogether()
    {
        await Fixture.DbContext.Users.InsertOneAsync(
            PoleUserFactory.Create("user-1", "user@example.com", null, null, "tenant-1", DateTime.UtcNow));
        using var scope = Services.CreateScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestAccountSetup>();

        var outcome = await request("user-1", TestAuditActors.User);

        Assert.True(outcome is AccountSetupRequested);
        Assert.Equal(1L, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.users/v1/account-setup-requested"));
        var record = Assert.Single(await Database.PlatformAuditRecordsAsync("pole/user.account-setup-requested"));
        Assert.Equal(("pole/user", "user-1", "user@example.com"),
            (record.Subjects[0].Type, record.Subjects[0].Id, record.Subjects[0].Name));
    }

    [Fact]
    public async Task RequestAccountSetup_UnknownUserStoresNothing()
    {
        using var scope = Services.CreateScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestAccountSetup>();

        var outcome = await request("missing", TestAuditActors.User);

        Assert.True(outcome is AccountSetupUserNotFound { UserId: "missing" });
        Assert.Equal(0L, await Fixture.DbContext.CountAllOutboxMessagesAsync("pole.users/v1/account-setup-requested"));
        Assert.Empty(await Database.PlatformAuditRecordsAsync("pole/user.account-setup-requested"));
    }

    private static CreateUserHandler CreateHandler(IServiceProvider provider, IIdentityProvider identityProvider) =>
        new(
            provider.GetRequiredService<EnsureUserEmailAvailable>(),
            provider.GetRequiredService<PersistCreatedUser>(),
            identityProvider,
            NullLogger<CreateUserHandler>.Instance,
            TimeProvider.System);

    private static IConfiguration CreateConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["KeycloakAdmin:BaseUrl"] = "https://keycloak.test",
                ["KeycloakAdmin:Realm"] = "pole",
                ["KeycloakAdmin:AdminClientId"] = "pole-admin",
                ["KeycloakAdmin:AdminClientSecret"] = "test-secret",
            })
        .Build();

    private sealed class FakeIdentityProvider(
        string userId
    ) : IIdentityProvider
    {
        public IdentityUserCreationFailed? CreateError { get; init; }
        public int CreateCalls { get; private set; }
        public List<string> DeletedUserIds { get; } = [];

        public Task<CreateIdentityUserOutcome> CreateUserAsync(
            CreateIdentityUser user,
            CancellationToken cancellationToken)
        {
            CreateCalls++;
            return Task.FromResult<CreateIdentityUserOutcome>(
                CreateError is null ? new IdentityUserCreated(userId) : CreateError);
        }

        public Task<SendAccountSetupOutcome> SendAccountSetupAsync(
            SendAccountSetupRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Exception? DeleteError { get; init; }

        public Task<bool> DeleteUserAsync(string deletedUserId, CancellationToken cancellationToken)
        {
            DeletedUserIds.Add(deletedUserId);
            return DeleteError is null ? Task.FromResult(true) : Task.FromException<bool>(DeleteError);
        }
    }
}
