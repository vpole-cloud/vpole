// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using Pole.Features.Core.Multitenancy;
using Pole.Features.GitOps.Application;
using Pole.Features.GitOps.Application.Endpoints.Sources;
using Pole.Features.GitOps.Application.Endpoints.Sources.Previews;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Contracts;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitProviders.Application.Common;
using Pole.Features.GitProviders.Domain;
using Pole.Tests.Integration.Http;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

public sealed partial class GitProviderConnectionInUseTests
{
    private const string InUse = "git-providers.connections.has-gitops-sources";

    private Func<Task>? afterUseCheck;
    private bool mayReadSources = true;
    private int usesChecked;

    private IMongoCollection<RepositorySource> Documents =>
        ApiServices.GetRequiredService<IMongoCollection<RepositorySource>>();

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);
        services.Replace(
            ServiceDescriptor.Scoped<ITenantPermissionEvaluator>(provider => new Evaluator(
                ActivatorUtilities.CreateInstance<TenantPermissionEvaluator>(provider),
                () => mayReadSources)));
        services.AddScoped<EnsureNoGitSourceUsesConnection>(provider => async (
            request, session,
            token) =>
        {
            var outcome = await ActivatorUtilities.CreateInstance<GitConnectionUse>(provider)
                .EnsureNoneAsync(request, session, token);
            usesChecked++;
            if (afterUseCheck is not { } interrupt)
                return outcome;
            afterUseCheck = null;
            await interrupt();
            return outcome;
        });
    }

    private async Task<GitProviderConnection> ConnectAsync(string name = "production-git", string installation = "42")
    {
        var connection = GitProviderConnectionFactory.Create(
            Data.TenantId,
            name,
            GitProviderKind.GitHub,
            installation,
            "1001",
            "acme",
            GitProviderAccountType.Organization,
            GitProviderRepositorySelection.Selected,
            Data.UserId,
            GitProviderConnectionFactory.DefaultOptions);
        await Fixture.DbContext.GitProviderConnections.InsertOneAsync(connection);
        return connection;
    }

    private Task<HttpResponseMessage> DisconnectAsync(string connectionId) =>
        Client.DeleteAsync($"/api/v1/git-provider-connections/{connectionId}");

    private Task<bool> ExistsAsync(string connectionId) =>
        Fixture.DbContext.GitProviderConnections.Find(item => item.Id == connectionId).AnyAsync();

    /// <summary>GitHub answers this for the first installation, as after an uninstall, a suspension or an outage.</summary>
    private void Refuse(HttpStatusCode answer) => GitHubClient.BeforeRepositoryRead = installation =>
        installation == "42"
            ? throw new GitHubApiException("GitHub refused the installation", answer)
            {
                Target = GitHubRequestTarget.Installation,
            }
            : Task.CompletedTask;

    private Task<HttpResponseMessage> PostSourceAsync(
        string connectionId,
        string branch = "main",
        bool publish = true)
    {
        if (publish)
            Publish(Group("repository-group"));
        return Client.PostAsJsonAsync(
            Root + "/",
            new CreateRepositorySourceBody(Guid.NewGuid(), "GitHub", connectionId, "9001", branch, "manifests"));
    }

    private async Task<RepositorySourceView> CreateSourceAsync(
        string connectionId,
        string branch = "main",
        bool publish = true)
    {
        using var response = await PostSourceAsync(connectionId, branch, publish);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RepositorySourceView>())!;
    }

    private async Task BringToAsync(RepositorySourceView source, GitSourceActivity activity)
    {
        if (activity == GitSourceActivity.Paused)
        {
            using var paused = await Client.PostAsJsonAsync(
                $"{Root}/{source.Id}/pause",
                new PauseRepositorySourceBody(source.Revision));
            Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
        }
        else if (activity == GitSourceActivity.Detaching)
        {
            await Run(source.Id);
            await PlanAsync(source.Id, new { intent = "Detach", expectedRevision = source.Revision });
        }

        Assert.Equal(activity, (await Read(source.Id))!.Activity);
    }

    private static object Move(RepositorySourceView source, string connectionId) => new
    {
        intent = "Relocation",
        expectedRevision = source.Revision,
        destination = new
        {
            provider = "GitHub",
            connectionId,
            externalRepositoryId = "9001",
            branch = "main",
            manifestDirectory = "manifests",
        },
    };

    private async Task<LifecyclePreviewView> CreatePlanAsync(string sourceId, object plan)
    {
        using var response = await Client.PostAsJsonAsync($"{Root}/{sourceId}/previews", plan);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<LifecyclePreviewView>())!;
    }

    private Task<HttpResponseMessage> ConfirmAsync(string sourceId, LifecyclePreviewView plan) =>
        Client.PostAsJsonAsync(
            $"{Root}/{sourceId}/previews/{plan.Id}/confirm",
            new { expectedRevision = plan.Revision });

    private async Task PlanAsync(string sourceId, object plan)
    {
        using var response = await ConfirmAsync(sourceId, await CreatePlanAsync(sourceId, plan));
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
    }

    private static (string Name, string Content) Group(string name) => ($"{name}.yaml", $"""
         apiVersion: gitops.vpole.cloud/v1alpha1
         kind: ResourceGroup
         metadata:
           name: {name}
         spec:
           description: From Git
         """);

    private static (string Name, string Content) DeclaredRepository(string connection) => ("application.yaml", $"""
         apiVersion: gitops.vpole.cloud/v1alpha1
         kind: SourceRepository
         metadata:
           name: application
         spec:
           connection: {connection}
           repositoryId: "9001"
           branch: main
         """);

    private void Publish(params (string Name, string Content)[] files)
    {
        GitHubClient.Snapshot = GitHubClient.Snapshot with
        {
            Paths = files.Select(file => $"manifests/{file.Name}").ToImmutableList(),
            FileContents = files.ToImmutableDictionary(file => $"manifests/{file.Name}", file => file.Content),
        };
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "repository"));
            foreach (var (name, content) in files)
                tar.WriteEntry(
                    new PaxTarEntry(TarEntryType.RegularFile, $"repository/manifests/{name}")
                    {
                        DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                    });
        }

        GitHubClient.ArchiveBytes = compressed.ToArray();
    }

    /// <summary>Every role that may disconnect also reads sources, so a caller without that is only possible here.</summary>
    private sealed class Evaluator(
        ITenantPermissionEvaluator production,
        Func<bool> mayReadSources
    ) : ITenantPermissionEvaluator
    {
        public TenantReadScope ReadScope => production.ReadScope;

        public bool Has(string permissionId) => (permissionId != GitOpsPermissions.Read || mayReadSources()) &&
            production.Has(permissionId);

        public bool Has(string permissionId, string resourceGroupId) => production.Has(permissionId, resourceGroupId);

        public TenantReadScope ReadScopeFor(string permissionId) => production.ReadScopeFor(permissionId);

        public TenantReadScope ReadScopeFor(ITenantReadScopedOperation operation) => production.ReadScopeFor(operation);
    }
}
