// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.GitProviders.Application;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Authorization;

[Collection(IntegrationTestCollection.Tenant3)]
public sealed class GitProvidersRoleMatrixTests(
    MongoReplicaSetFixture fixture
) : RoleMatrixTestBase(fixture)
{
    private const string Connections = "/api/v1/git-provider-connections";
    private const string SourceRepositories = "/api/v1/source-repositories";

    public static TheoryData<GuardedAction> Actions =>
        new()
        {
            new GuardedAction(
                "list provider connections",
                "GET",
                $"{Connections}/",
                GitProvidersPermissions.Read,
                TenantRole.Viewer),
            new GuardedAction(
                "begin GitHub installation",
                "POST",
                $"{Connections}/github/install",
                GitProvidersPermissions.Manage,
                TenantRole.Admin,
                new { technicalName = "github-matrix" }),
            new GuardedAction(
                "complete GitHub installation",
                "POST",
                $"{Connections}/github/complete",
                GitProvidersPermissions.Manage,
                TenantRole.Admin,
                new { confirmationToken = new string('a', 43) }),
            new GuardedAction(
                "authorize GitHub",
                "POST",
                $"{Connections}/github/authorize",
                GitProvidersPermissions.Manage,
                TenantRole.Admin),
            new GuardedAction(
                "list the installations of a GitHub setup",
                "POST",
                $"{Connections}/github/installations",
                GitProvidersPermissions.Manage,
                TenantRole.Admin,
                new { setupToken = new string('a', 43) }),
            new GuardedAction(
                "connect a chosen GitHub installation",
                "POST",
                $"{Connections}/github/connect",
                GitProvidersPermissions.Manage,
                TenantRole.Admin,
                new { setupToken = new string('a', 43), installationId = "42", technicalName = "github-matrix" }),
            new GuardedAction(
                "delete provider connection",
                "DELETE",
                $"{Connections}/{GuardedAction.NewId()}",
                GitProvidersPermissions.Manage,
                TenantRole.Admin),
            new GuardedAction(
                "link provider repository",
                "POST",
                $"{Connections}/{GuardedAction.NewId()}/repositories/1/links",
                GitProvidersPermissions.Manage,
                TenantRole.Admin,
                new { technicalName = "matrix-repository", branch = "main" }),
            new GuardedAction(
                "delete source repository",
                "DELETE",
                $"{SourceRepositories}/{GuardedAction.NewId()}",
                GitProvidersPermissions.Manage,
                TenantRole.Admin),
        };

    [Theory]
    [MemberData(nameof(Actions))]
    public Task Built_in_roles_receive_their_permissions(GuardedAction action) => AssertRoleMatrixAsync(action);
}
