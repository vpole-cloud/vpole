// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pole.Features.ContainerRegistries.Application.Common;
using Pole.Features.ContainerRegistries.Application.Harbor;
using Pole.Features.ContainerRegistries.Contracts;
using Xunit;
using Xunit.Sdk;

namespace Pole.Tests.Integration.ContainerRegistries;

public sealed class HarborContainerRegistryClientTests
{
    private const string AttemptId = "0123456789abcdef0123456789abcdef";
    private const string BuildRobotName = $"pole-build-{AttemptId}";

    [Fact]
    public async Task Provisioning_CreatesPrivateProjectAndLeastPrivilegeRobots()
    {
        var projectLookups = 0;
        var robotBodies = new List<string>();
        var handler = new DelegateHandler(async request =>
        {
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api/v2.0/projects")
            {
                projectLookups++;
                return Json(
                    HttpStatusCode.OK,
                    projectLookups == 1 ? "[]" : """[{ "project_id": 17, "name": "pole-test" }]""");
            }

            if (request.Method == HttpMethod.Post && path == "/api/v2.0/projects")
            {
                var body = await request.Content!.ReadAsStringAsync();
                Assert.Contains("\"project_name\":\"pole-test\"", body, StringComparison.Ordinal);
                Assert.Contains("\"public\":false", body, StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2.0/robots", path);
            robotBodies.Add(await request.Content!.ReadAsStringAsync());
            var id = robotBodies.Count == 1 ? 21 : 22;
            var name = robotBodies.Count == 1 ? "robot$build" : "robot$runtime";
            var secret = robotBodies.Count == 1 ? "build-secret" : "pull-secret";
            return Json(
                HttpStatusCode.Created,
                $$"""
                  { "id": {{id}}, "name": "{{name}}", "secret": "{{secret}}", "expires_at": -1 }
                  """);
        });
        var client = CreateClient(handler);

        var result = await client.ProvisionProjectAsync(
            new RegistryProjectProvisioningRequest("tenant", "pole-test", AttemptId));

        var provisioned = Assert.IsType<ProvisionedRegistryProject>(result.Value);
        Assert.Equal("17", provisioned.ExternalProjectId);
        Assert.Equal("build-secret", provisioned.BuildCredential.Secret);
        Assert.Equal("pull-secret", provisioned.PullCredential.Secret);
        Assert.Equal(2, robotBodies.Count);
        Assert.Contains($"\"name\":\"pole-build-{AttemptId}\"", robotBodies[0], StringComparison.Ordinal);
        Assert.Contains($"\"name\":\"pole-runtime-{AttemptId}\"", robotBodies[1], StringComparison.Ordinal);
        Assert.Contains("\"namespace\":\"pole-test\"", robotBodies[0], StringComparison.Ordinal);
        Assert.Contains("\"action\":\"push\"", robotBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\"action\":\"push\"", robotBodies[1], StringComparison.Ordinal);
        Assert.Contains("\"action\":\"pull\"", robotBodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task PartialRobotFailure_ReturnsFailureForDurableCallerOwnedCleanup()
    {
        var robotRequests = 0;
        var handler = new DelegateHandler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, """[{ "project_id": 17, "name": "pole-test" }]""");
            robotRequests++;
            _ = await request.Content!.ReadAsStringAsync();
            return robotRequests == 1
                ? Json(
                    HttpStatusCode.Created,
                    """
                    { "id": 21, "name": "robot$build", "secret": "build-secret", "expires_at": -1 }
                    """)
                : Json(HttpStatusCode.InternalServerError, """{ "message": "build-secret leaked upstream" }""");
        });
        var client = CreateClient(handler);

        var result = await client.ProvisionProjectAsync(
            new RegistryProjectProvisioningRequest("tenant", "pole-test", AttemptId));

        var failed = Assert.IsType<ContainerRegistryProviderError>(result.Value);
        Assert.Equal(2, robotRequests);
        Assert.IsType<ContainerRegistryProviderUnavailable>(failed.Value);
        Assert.DoesNotContain("build-secret", failed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PullRobotTimeout_ReturnsFailureForDurableCallerOwnedCleanup()
    {
        var robotRequests = 0;
        var handler = new DelegateHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Json(HttpStatusCode.OK, """[{ "project_id": 17, "name": "pole-test" }]"""));

            robotRequests++;
            return robotRequests == 1
                ? Task.FromResult(
                    Json(
                        HttpStatusCode.Created,
                        """
                        { "id": 21, "name": "robot$build", "secret": "build-secret", "expires_at": -1 }
                        """))
                : Task.FromException<HttpResponseMessage>(new TaskCanceledException("simulated timeout"));
        });
        var client = CreateClient(handler);

        var result = await client.ProvisionProjectAsync(
            new RegistryProjectProvisioningRequest("tenant", "pole-test", AttemptId));

        var failed = Assert.IsType<ContainerRegistryProviderError>(result.Value);
        Assert.Equal(2, robotRequests);
        Assert.IsType<ContainerRegistryProviderUnavailable>(failed.Value);
    }

    [Fact]
    public async Task ArtifactLookup_MapsDigestAndDoubleEscapesNestedRepositoryName()
    {
        var handler = new DelegateHandler(request =>
        {
            Assert.Equal(
                "/api/v2.0/projects/pole-test/repositories/service%252Fapi/artifacts/build-42",
                request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(HttpStatusCode.OK, """{ "digest": "sha256:abc", "size": 1234 }"""));
        });
        var client = CreateClient(handler);

        var result = await client.GetArtifactAsync(
            new GetRegistryArtifactRequest(
                ProjectName: "pole-test",
                RepositoryName: "service/api",
                Reference: "build-42"));

        var artifact = Assert.IsType<RegistryArtifact>(result.Value);
        Assert.Equal("sha256:abc", artifact.Digest);
        Assert.Equal(1234, artifact.SizeBytes);
    }

    [Fact]
    public async Task RobotCleanupAttemptsEveryRobotAndReturnsFailureWithoutDeletingProjectResources()
    {
        var calls = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add($"{request.Method} {path}");
            return Task.FromResult(
                (request.Method, path) switch
                {
                    ({ } method, "/api/v2.0/robots/21") when method == HttpMethod.Delete => new HttpResponseMessage(
                        HttpStatusCode.InternalServerError),
                    ({ } method, "/api/v2.0/robots/22") when method == HttpMethod.Delete => new HttpResponseMessage(
                        HttpStatusCode.NotFound),
                    _ => throw new XunitException($"Unexpected Harbor request: {request.Method} {path}"),
                });
        });
        var client = CreateClient(handler);

        var result = await client.DeleteRobotCredentialsAsync(
        [
            new RegistryRobotCleanupTarget("pole-test", $"pole-build-{AttemptId}", "21"),
            new RegistryRobotCleanupTarget("pole-test", $"pole-runtime-{AttemptId}", "22"),
        ]);

        var failed = Assert.IsType<ContainerRegistryProviderError>(result.Value);
        Assert.IsType<ContainerRegistryProviderUnavailable>(failed.Value);
        Assert.Equal(
            [
                "DELETE /api/v2.0/robots/21",
                "DELETE /api/v2.0/robots/22",
            ],
            calls);
        Assert.DoesNotContain(calls, call => call.Contains("/projects/", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, call => call.Contains("/repositories/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RobotCleanupByName_SearchesOnlyTheRequestedProject()
    {
        using var harbor = new FakeHarborApi();
        harbor.AddProject(17, "project");
        harbor.AddProject(18, "other-project");
        harbor.AddProjectRobot(21, projectId: 17, BuildRobotName);
        harbor.AddProjectRobot(22, projectId: 18, BuildRobotName);

        var result = await DeleteByNameAsync(harbor, "project", BuildRobotName);

        Assert.Equal(1, Assert.IsType<RegistryRobotCleanupResult>(result.Value).MatchedByNameCount);
        Assert.Equal([22], harbor.RobotIds);
        Assert.Equal(
            [
                "GET /api/v2.0/projects?name=project&page=1&page_size=100",
                $"GET /api/v2.0/robots?q=Level%3Dproject%2CProjectID%3D17%2Cname%3D~{BuildRobotName}&page=1&page_size=100",
                "DELETE /api/v2.0/robots/21",
            ],
            harbor.Calls);
    }

    [Fact]
    public async Task RobotCleanupByName_ReadsEveryPageBeforeTheFirstDeletionAndDeletesOnlyTheExactName()
    {
        using var harbor = new FakeHarborApi();
        harbor.AddProject(17, "project");
        for (var index = 0; index < 150; index++)
            harbor.AddProjectRobot(1000 + index, projectId: 17, $"a{index:000}-{BuildRobotName}");
        harbor.AddProjectRobot(21, projectId: 17, BuildRobotName);

        var result = await DeleteByNameAsync(harbor, "project", BuildRobotName);

        Assert.Equal(1, Assert.IsType<RegistryRobotCleanupResult>(result.Value).MatchedByNameCount);
        Assert.Equal(150, harbor.RobotIds.Count);
        Assert.DoesNotContain(21, harbor.RobotIds);
        Assert.Equal(["GET", "GET", "GET", "DELETE"], harbor.Calls.Select(call => call.Split(' ')[0]));
    }

    [Fact]
    public async Task RobotCleanupByName_FindsTheProjectOnALaterPage()
    {
        using var harbor = new FakeHarborApi();
        for (var index = 0; index < 100; index++)
            harbor.AddProject(1000 + index, $"a{index:000}-project");
        harbor.AddProject(17, "project");
        harbor.AddProjectRobot(21, projectId: 17, BuildRobotName);

        var result = await DeleteByNameAsync(harbor, "project", BuildRobotName);

        Assert.Equal(1, Assert.IsType<RegistryRobotCleanupResult>(result.Value).MatchedByNameCount);
        Assert.Empty(harbor.RobotIds);
    }

    [Fact]
    public async Task RobotCleanupByName_TreatsARobotDeletedAfterTheSearchAsDeleted()
    {
        using var harbor = new FakeHarborApi();
        harbor.AddProject(17, "project");
        harbor.AddProjectRobot(21, projectId: 17, BuildRobotName);
        harbor.BeforeRobotDeletion = harbor.RemoveRobot;

        var result = await DeleteByNameAsync(harbor, "project", BuildRobotName);

        Assert.Equal(1, Assert.IsType<RegistryRobotCleanupResult>(result.Value).MatchedByNameCount);
        Assert.Equal("DELETE /api/v2.0/robots/21", harbor.Calls[^1]);
    }

    [Fact]
    public async Task RobotCleanupByName_FindsNothingWhenTheProjectIsMissingAndLogsItOnce()
    {
        using var harbor = new FakeHarborApi();
        harbor.AddProject(18, "other-project");
        harbor.AddProjectRobot(22, projectId: 18, BuildRobotName);
        var logger = new RecordingLogger();

        var result = await CreateClient(harbor, logger)
            .DeleteRobotCredentialsAsync(
            [
                new RegistryRobotCleanupTarget("project", BuildRobotName, null),
                new RegistryRobotCleanupTarget("project", $"pole-runtime-{AttemptId}", null),
            ]);

        Assert.Equal(0, Assert.IsType<RegistryRobotCleanupResult>(result.Value).MatchedByNameCount);
        Assert.Equal([22], harbor.RobotIds);
        var (level, message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, level);
        Assert.Contains("Harbor project project was not found", message, StringComparison.Ordinal);
        Assert.DoesNotContain("admin", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RobotCleanupByName_ReportsAFailedProjectSearchInsteadOfAMissingProject()
    {
        using var harbor = new FakeHarborApi { ProjectListFailure = HttpStatusCode.Forbidden };
        harbor.AddProject(17, "project");
        harbor.AddProjectRobot(21, projectId: 17, BuildRobotName);

        var result = await DeleteByNameAsync(harbor, "project", BuildRobotName);

        var failed = Assert.IsType<ContainerRegistryProviderError>(result.Value);
        Assert.IsType<ContainerRegistryProviderUnavailable>(failed.Value);
        Assert.Equal([21], harbor.RobotIds);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RobotCleanupByName_DeletesNothingAndReportsAFailureWhenARobotPageFails(int failingPage)
    {
        using var harbor = new FakeHarborApi { FailingRobotPage = failingPage };
        harbor.AddProject(17, "project");
        harbor.AddProjectRobot(21, projectId: 17, BuildRobotName);
        for (var index = 0; index < 100; index++)
            harbor.AddProjectRobot(1000 + index, projectId: 17, $"{BuildRobotName}-{index}");

        var result = await DeleteByNameAsync(harbor, "project", BuildRobotName);

        var failed = Assert.IsType<ContainerRegistryProviderError>(result.Value);
        Assert.IsType<ContainerRegistryProviderUnavailable>(failed.Value);
        Assert.Equal(101, harbor.RobotIds.Count);
    }

    [Theory]
    [InlineData("~build")]
    [InlineData("buil")]
    [InlineData("a_b")]
    [InlineData("a+build")]
    [InlineData("[1~2]")]
    [InlineData("{build axb}")]
    [InlineData("build,Level=system")]
    [InlineData("build,ProjectID=18")]
    [InlineData("a,b")]
    [InlineData("a%2Cb")]
    public async Task RobotCleanupByName_DeletesNothingForANameWithAMeaningInHarborQueries(string requestedName)
    {
        using var harbor = new FakeHarborApi();
        harbor.AddProject(17, "project");
        harbor.AddProject(18, "other-project");
        harbor.AddProjectRobot(21, projectId: 17, "build");
        harbor.AddProjectRobot(22, projectId: 17, "axb");
        harbor.AddProjectRobot(23, projectId: 18, "build");
        harbor.AddSystemRobot(24, "build");

        await DeleteByNameAsync(harbor, "project", requestedName);

        Assert.Equal([21, 22, 23, 24], harbor.RobotIds.Order());
    }

    [Fact]
    public async Task DeletingProject_DeletesRepositoriesBeforeDeletingProject()
    {
        var calls = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add($"{request.Method} {path}{request.RequestUri.Query}");
            return (request.Method, path) switch
            {
                ({ } method, "/api/v2.0/projects/17") when method == HttpMethod.Get => Task.FromResult(
                    Json(HttpStatusCode.OK, """{ "project_id": 17, "name": "pole-test" }""")),
                ({ } method, "/api/v2.0/projects/pole-test/repositories") when method == HttpMethod.Get =>
                    Task.FromResult(
                        Json(
                            HttpStatusCode.OK,
                            """
                            [{ "name": "pole-test/web-services/service-1" }]
                            """)),
                ({ } method, "/api/v2.0/projects/pole-test/repositories/web-services%252Fservice-1") when
                    method == HttpMethod.Delete => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)),
                ({ } method, "/api/v2.0/projects/17") when method == HttpMethod.Delete => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)),
                _ => throw new XunitException($"Unexpected Harbor request: {request.Method} {path}"),
            };
        });
        var client = CreateClient(handler);

        var result = await client.DeleteProjectAsync("17");

        Assert.IsType<RegistryProjectDeleted>(result.Value);
        Assert.Equal(
            [
                "GET /api/v2.0/projects/17",
                "GET /api/v2.0/projects/pole-test/repositories?page=1&page_size=100",
                "DELETE /api/v2.0/projects/pole-test/repositories/web-services%252Fservice-1",
                "DELETE /api/v2.0/projects/17",
            ],
            calls);
    }

    [Fact]
    public async Task NetworkFailure_DoesNotExposeTransportMessage()
    {
        var client = CreateClient(new ThrowingHandler());

        var result = await client.GetArtifactAsync(
            new GetRegistryArtifactRequest(ProjectName: "pole-test", RepositoryName: "service", Reference: "tag"));

        var failed = Assert.IsType<ContainerRegistryArtifactLookupError>(result.Value);
        var providerError = Assert.IsType<ContainerRegistryProviderError>(failed.Value);
        Assert.IsType<ContainerRegistryProviderUnavailable>(providerError.Value);
        Assert.DoesNotContain("admin-secret", failed.ToString(), StringComparison.Ordinal);
    }

    private static Task<DeleteRegistryRobotCredentialsOutcome> DeleteByNameAsync(
        FakeHarborApi harbor,
        string projectName,
        string robotName) => CreateClient(harbor)
        .DeleteRobotCredentialsAsync([new RegistryRobotCleanupTarget(projectName, robotName, null)]);

    private static HarborContainerRegistryClient CreateClient(
        HttpMessageHandler handler,
        ILogger<HarborContainerRegistryClient>? logger = null) => new(
        new HttpClient(handler),
        new HarborOptions
        {
            Enabled = true,
            BaseUrl = "https://harbor.test",
            RegistryHost = "harbor.test",
            Username = "admin",
            Password = "admin-secret",
        },
        logger ?? NullLogger<HarborContainerRegistryClient>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json) => new(statusCode)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class RecordingLogger : ILogger<HarborContainerRegistryClient>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception) + exception));
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responseFactory
    ) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => responseFactory(request);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("transport details containing admin-secret");
    }
}
