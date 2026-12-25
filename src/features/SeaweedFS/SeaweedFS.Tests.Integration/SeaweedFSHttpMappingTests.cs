// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MongoDB.Bson;
using Pole.Actors;
using Pole.Features.ComputeProfiles.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Contracts;
using Pole.Features.Quotas.Contracts;
using Pole.Features.ResourceConnections.Contracts;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.ResourceGroups.Contracts;
using Pole.Features.SeaweedFS.Application.Commands;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Application.Services;
using Pole.Features.SeaweedFS.Domain;
using Pole.Features.SeaweedFS.Tests.Integration.Infrastructure;
using Pole.Features.Secrets.Contracts;
using Pole.Features.StorageProfiles.Contracts;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Integration;

/// <summary>
/// Proves how each endpoint maps each of its outcomes to HTTP. The mediator is replaced, so handlers do not run; the
/// handler tests prove when each outcome occurs.
/// </summary>
[Collection(SeaweedFSCollection.Name)]
public sealed class SeaweedFSHttpMappingTests(
    SeaweedFSHostFixture fixture
) : SeaweedFSHostTestBase(fixture)
{
    private const string Instance = "6a700026b213917a38c380b1";
    private const string BucketId = "6a700026b213917a38c380b2";
    private const string BucketRoute = Instance + "/buckets/" + BucketId;

    private static readonly SeaweedFSConflict Conflict = new("test-conflict");
    private static readonly SeaweedFSNotFound NotFound = new();
    private static readonly SeaweedFSCredentialFailure CredentialFailure = new();
    private static readonly SeaweedFSCredentialsDto Credentials = new("test-access", "test-secret");
    private static readonly object Revision = new { expectedRevision = 1 };

    private static readonly SeaweedFSServiceDto Service = new(
        Instance,
        "media",
        Instance,
        new(SeaweedFSMode.SingleNode, new(1, Instance)),
        ImmutableHashSet<string>.Empty,
        null,
        1,
        SeaweedFSLifecycleState.Active,
        null);

    private static readonly SeaweedFSBucketDto Bucket = new(
        BucketId,
        Instance,
        "assets",
        Instance,
        1,
        SeaweedFSLifecycleState.Active,
        null);

    private static readonly Row[] Rows =
    [
        .. Create(),
        new("GET", "", null, new ListSeaweedFSOutcome([], 0, 1, 20), 200),
        new("GET", "capacity?mode=SingleNode&sizeGb=1", null, new GetSeaweedFSCapacityOutcome(3, 4), 200),

        new("GET", Instance, null, new GetSeaweedFSServiceOutcome(Service), 200),
        new("GET", Instance, null, new GetSeaweedFSServiceOutcome(NotFound), 404, "seaweedfs.not-found"),

        .. Commands(),

        new(
            "GET",
            "media/deletion",
            null,
            new GetSeaweedFSServiceDeletionOutcome(new ResourceDeletionConnections(null, [], 0)),
            200),
        new(
            "GET",
            "media/deletion",
            null,
            new GetSeaweedFSServiceDeletionOutcome(new SeaweedFSNameNotFound("media")),
            404,
            "seaweedfs.not-found"),

        .. Reveal(
            Instance,
            new GetSeaweedFSCredentialsOutcome(Credentials),
            new GetSeaweedFSCredentialsOutcome(NotFound),
            new GetSeaweedFSCredentialsOutcome(Conflict),
            new GetSeaweedFSCredentialsOutcome(CredentialFailure)),

        new(
            "GET",
            Instance + "/buckets",
            null,
            new ListSeaweedFSBucketsOutcome(new SeaweedFSBucketList([Bucket])),
            200),
        new("GET", Instance + "/buckets", null, new ListSeaweedFSBucketsOutcome(NotFound), 404, "seaweedfs.not-found"),

        .. Issue(
            Instance + "/buckets",
            new { name = "assets" },
            new CreateSeaweedFSBucketOutcome(Bucket),
            new CreateSeaweedFSBucketOutcome(NotFound),
            new CreateSeaweedFSBucketOutcome(Conflict),
            new CreateSeaweedFSBucketOutcome(CredentialFailure)),

        new("DELETE", Delete(BucketRoute), null, new DeleteSeaweedFSBucketOutcome(Bucket), 200),
        new(
            "DELETE",
            Delete(BucketRoute),
            null,
            new DeleteSeaweedFSBucketOutcome(NotFound),
            404,
            "seaweedfs.not-found"),
        new(
            "DELETE",
            Delete(BucketRoute),
            null,
            new DeleteSeaweedFSBucketOutcome(Conflict),
            409,
            "seaweedfs.test-conflict"),

        .. Restore(
            BucketRoute,
            new RestoreSeaweedFSBucketOutcome(Bucket),
            new RestoreSeaweedFSBucketOutcome(NotFound),
            new RestoreSeaweedFSBucketOutcome(Conflict)),

        .. Issue(
            BucketRoute + "/rotate-credentials",
            Revision,
            new RotateSeaweedFSBucketCredentialsOutcome(Bucket),
            new RotateSeaweedFSBucketCredentialsOutcome(NotFound),
            new RotateSeaweedFSBucketCredentialsOutcome(Conflict),
            new RotateSeaweedFSBucketCredentialsOutcome(CredentialFailure)),

        .. Reveal(
            BucketRoute,
            new GetSeaweedFSBucketCredentialsOutcome(Credentials),
            new GetSeaweedFSBucketCredentialsOutcome(NotFound),
            new GetSeaweedFSBucketCredentialsOutcome(Conflict),
            new GetSeaweedFSBucketCredentialsOutcome(CredentialFailure)),
    ];

    public static TheoryData<string> Names
    {
        get
        {
            var names = new TheoryData<string>();
            foreach (var row in Rows)
                names.Add(row.Name);
            return names;
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Every_outcome_has_its_status_code_and_problem_code(string name)
    {
        var row = Rows.Single(item => item.Name == name);
        Case.Fakes.MediatorOutcome = row.Outcome;
        using var client = Case.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(row.Method), Route + row.Path);
        if (row.Body is not null)
            request.Content = JsonContent.Create(row.Body, options: Json);

        using var response = await client.SendAsync(request);

        var content = await response.Content.ReadAsStringAsync();
        Assert.True((HttpStatusCode)row.Status == response.StatusCode, content);
        if (row.Code is not null)
        {
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(row.Code, JsonDocument.Parse(content).RootElement.GetProperty("code").GetString());
        }

        // Credential responses must never be cached, whatever their outcome.
        if (row.Path.EndsWith("/credentials", StringComparison.Ordinal))
            Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public void Every_case_of_every_endpoint_outcome_has_a_mapping_row()
    {
        var mapped = Rows.Where(row => IsUnion(row.Outcome.GetType()))
            .GroupBy(row => row.Outcome.GetType())
            .ToDictionary(group => group.Key, group => group.Select(row => row.Case).ToHashSet());

        foreach (var (outcome, cases) in mapped)
            Assert.Equal(
                Cases(outcome).Select(item => item.Name).Order(StringComparer.Ordinal),
                cases.Select(item => item.Name).Order(StringComparer.Ordinal));

        Assert.Equal(
            Cases(typeof(SeaweedFSCommandError)).Select(item => item.Name).Order(StringComparer.Ordinal),
            Rows.Where(row => row is { Outcome: SeaweedFSCommandOutcome, Status: >= 400 })
                .Select(row => row.Refusal == typeof(TestDeclined) ? nameof(ActorDeclined) : row.Refusal.Name)
                .Order(StringComparer.Ordinal));

        var endpointOutcomes = typeof(CreateSeaweedFSServiceOutcome).Assembly.GetTypes()
            .Where(type => type.Namespace?.StartsWith(
                    "Pole.Features.SeaweedFS.Application.Endpoints.",
                    StringComparison.Ordinal) == true &&
                type.Name.EndsWith("Outcome", StringComparison.Ordinal))
            .Select(type => type.Name)
            .Append(nameof(SeaweedFSCommandOutcome))
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            endpointOutcomes,
            Rows.Select(row => row.Outcome.GetType().Name).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>One mapping serves every command, so the change has all rows and the others only a success and a refusal.</summary>
    private static IEnumerable<Row> Commands()
    {
        var placement = JsonSerializer.Deserialize<PlacementSummaryDto>("{}", Json)!;
        var saved = new SeaweedFSCommandOutcome(new SeaweedFSSaved(Instance, placement));
        Row Refused(SeaweedFSCommandError error, int status, string code) => new(
            "PUT",
            "media",
            new { tags = new[] { "blue" } },
            new SeaweedFSCommandOutcome(error),
            status,
            code);

        return
        [
            new("PUT", "media", new { tags = new[] { "blue" } }, saved, 202),
            new("POST", "media/restore", null, saved, 202),
            new("DELETE", "media", null, saved, 202),
            new(
                "DELETE",
                "media",
                null,
                new SeaweedFSCommandOutcome(new SeaweedFSCommandError(new SeaweedFSConnectionsNotConfirmed(Instance))),
                409,
                "seaweedfs.connections-not-confirmed"),
            new(
                "POST",
                "media/restore",
                null,
                new SeaweedFSCommandOutcome(new SeaweedFSCommandError(new SeaweedFSRestoreUnavailable(Instance))),
                409,
                "seaweedfs.restore-unavailable"),
            Refused(new SeaweedFSNameNotFound("media"), 404, "seaweedfs.not-found"),
            Refused(new SeaweedFSServiceNameAlreadyExists("media"), 409, "seaweedfs.name-conflict"),
            Refused(
                new SeaweedFSReferenceUnavailable(SeaweedFSReference.StorageProfile, "missing"),
                422,
                "seaweedfs.reference-unavailable"),
            Refused(new SeaweedFSRuntimeClassUnsupported(), 422, "seaweedfs.runtime-class-unsupported"),
            Refused(
                new DeploymentTargetNewWorkloadAdmissionError(new NoDeploymentTargetAcceptsWorkloads()),
                409,
                "deployment-targets.no-workload-target"),
            Refused(
                new ComputeProfileResolutionError(new ComputeProfileNotFound(Instance)),
                404,
                "compute-profiles.not-found"),
            Refused(
                new StorageProfileResolutionError(new StorageProfileNotFound(Instance)),
                404,
                "storage-profiles.not-found"),
            Refused(
                new ResourceRegistrationMutationError(new ResourceRegistrationResourceGroupNotFound(Instance)),
                404,
                "resource-groups.not-found"),
            Refused(
                new CreateResourceDeploymentError(new ResourcePlacementUnavailable(Instance)),
                409,
                "resource-deployments.placement-unavailable"),
            Refused(
                new ResourceDeploymentMutationError(new ResourceDeploymentChanged(Instance, Instance)),
                409,
                "resource-deployments.changed"),
            Refused(new PostgresManagedDatabaseUnavailable(), 422, "seaweedfs.metadata-postgres-unavailable"),
            Refused(
                new PostgresManagedDatabaseIneligible(PostgresManagedDatabaseIneligibility.SynchronousHaRequired),
                422,
                "seaweedfs.metadata-postgres-ineligible"),
            Refused(new PostgresManagedDatabaseChanged(), 409, "seaweedfs.metadata-postgres-changed"),
            Refused(
                new PostgresManagedDatabaseProtectionUnavailable(),
                503,
                "seaweedfs.metadata-protection-unavailable"),
            Refused(new ManagedSecretEncryptionUnavailable(), 503, "seaweedfs.encryption-unavailable"),
            Refused(new ManagedSecretReferenceRejected(), 409, "seaweedfs.secret-reference-rejected"),
            Refused(new ManagedSecretChanged(), 409, "seaweedfs.secret-changed"),
            Refused(new ManagedSecretUnavailable(), 409, "seaweedfs.secret-unavailable"),
            Refused(new SeaweedFSRevisionChanged(Instance), 412, "seaweedfs.revision-changed"),
            Refused(new SeaweedFSUpdateConflict(Instance), 409, "seaweedfs.concurrent-change"),
            Refused(new SeaweedFSUpdateUnavailable(Instance), 409, "seaweedfs.update-unavailable"),
            Refused(
                new SeaweedFSFixedFieldChanged(Instance, SeaweedFSFixedField.Mode),
                422,
                "seaweedfs.fixed-after-creation"),
            Refused(new SeaweedFSGitOwnedConfiguration(Instance), 409, "seaweedfs.git-owned-configuration"),
            Refused(
                new QuotaExecutionError(
                    new QuotaReservationError(new QuotaExceeded(SeaweedFSStorageGbQuota.QuotaKey, 1, 2, 0))),
                422,
                "quotas.reservation.exceeded"),
            Refused(new TestDeclined(), 409, "actor.declined"),
        ];
    }

    private static IEnumerable<Row> Create()
    {
        Row Row(CreateSeaweedFSServiceOutcome outcome, int status, string? code = null) => new(
            "POST",
            "",
            SeaweedFSTestData.CreateBody(Instance, "media"),
            outcome,
            status,
            code);

        var placement = JsonSerializer.Deserialize<PlacementSummaryDto>("{}", Json)!;
        return
        [
            Row(new CreateSeaweedFSServiceResponse(Instance, placement), 202),
            Row(new SeaweedFSServiceNameAlreadyExists("media"), 409, "seaweedfs.name-conflict"),
            Row(new SeaweedFSRuntimeClassUnsupported(), 422, "seaweedfs.runtime-class-unsupported"),
            Row(
                new DeploymentTargetNewWorkloadAdmissionError(new NoDeploymentTargetAcceptsWorkloads()),
                409,
                "deployment-targets.no-workload-target"),
            Row(
                new ComputeProfileResolutionError(new ComputeProfileNotFound(Instance)),
                404,
                "compute-profiles.not-found"),
            Row(
                new StorageProfileResolutionError(new StorageProfileNotFound(Instance)),
                404,
                "storage-profiles.not-found"),
            Row(
                new CreateResourceDeploymentError(new ResourcePlacementUnavailable(Instance)),
                409,
                "resource-deployments.placement-unavailable"),
            Row(
                new ResourceRegistrationMutationError(new ResourceRegistrationResourceGroupNotFound(Instance)),
                404,
                "resource-groups.not-found"),
            Row(
                new QuotaExecutionError(
                    new QuotaReservationError(new QuotaExceeded(SeaweedFSStorageGbQuota.QuotaKey, 1, 2, 0))),
                422,
                "quotas.reservation.exceeded"),
            Row(new ManagedSecretEncryptionUnavailable(), 503, "seaweedfs.encryption-unavailable"),
            Row(new ManagedSecretReferenceRejected(), 409, "seaweedfs.secret-reference-rejected"),
            Row(new ManagedSecretChanged(), 409, "seaweedfs.secret-changed"),
            Row(new ManagedSecretUnavailable(), 409, "seaweedfs.secret-unavailable"),
            Row(new PostgresManagedDatabaseUnavailable(), 422, "seaweedfs.metadata-postgres-unavailable"),
            Row(
                new PostgresManagedDatabaseIneligible(PostgresManagedDatabaseIneligibility.SynchronousHaRequired),
                422,
                "seaweedfs.metadata-postgres-ineligible"),
            Row(new PostgresManagedDatabaseChanged(), 409, "seaweedfs.metadata-postgres-changed"),
            Row(
                new PostgresManagedDatabaseProtectionUnavailable(),
                503,
                "seaweedfs.metadata-protection-unavailable"),
        ];
    }

    private sealed record TestDeclined : ActorDeclined;

    private static string Delete(string path) => path + "?expectedRevision=1";

    private static Row[] Restore(
        string path,
        object success,
        object notFound,
        object conflict) =>
    [
        new("POST", path + "/restore", Revision, success, 200),
        new("POST", path + "/restore", Revision, notFound, 404, "seaweedfs.not-found"),
        new("POST", path + "/restore", Revision, conflict, 409, "seaweedfs.test-conflict"),
    ];

    private static Row[] Issue(
        string path,
        object body,
        object success,
        object notFound,
        object conflict,
        object failure) =>
    [
        new("POST", path, body, success, 200),
        new("POST", path, body, notFound, 404, "seaweedfs.not-found"),
        new("POST", path, body, conflict, 409, "seaweedfs.test-conflict"),
        new("POST", path, body, failure, 503, "seaweedfs.credentials-unavailable"),
    ];

    private static Row[] Reveal(
        string path,
        object success,
        object notFound,
        object conflict,
        object failure) =>
    [
        new("GET", path + "/credentials", null, success, 200),
        new("GET", path + "/credentials", null, notFound, 404, "seaweedfs.not-found"),
        new("GET", path + "/credentials", null, conflict, 409, "seaweedfs.test-conflict"),
        new("GET", path + "/credentials", null, failure, 503, "seaweedfs.credentials-unavailable"),
    ];

    private static bool IsUnion(Type type) => type.IsValueType && type.GetProperty("Value") is not null;

    private static IEnumerable<Type> Cases(Type union) => union.GetConstructors()
        .Where(constructor => constructor.GetParameters().Length == 1)
        .Select(constructor => constructor.GetParameters()[0].ParameterType);

    private sealed record Row(
        string Method,
        string Path,
        object? Body,
        object Outcome,
        int Status,
        string? Code = null
    )
    {
        public Type Case => IsUnion(Outcome.GetType())
            ? Outcome.GetType().GetProperty("Value")!.GetValue(Outcome)!.GetType()
            : Outcome.GetType();

        /// <summary>The refusal itself, when the outcome holds a union of refusals.</summary>
        public Type Refusal => Outcome is SeaweedFSCommandOutcome { Value: SeaweedFSCommandError error }
            ? error.Value!.GetType()
            : Case;

        // The change and the restore share one outcome, so the route tells them apart.
        public string Name => Outcome is SeaweedFSCommandOutcome
            ? $"{Method} {Path}: {Refusal.Name}"
            : $"{Outcome.GetType().Name}: {Case.Name}";
    }
}
