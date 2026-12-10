// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FluentValidation;
using Pole.ASP.Helpers;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.SeaweedFS.Application.Common;
using Pole.Features.SeaweedFS.Application.Endpoints.Buckets;
using Pole.Features.SeaweedFS.Application.Endpoints.Services;
using Pole.Features.SeaweedFS.Domain;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests;

/// <summary>Every rule starts from an accepted request and changes one value.</summary>
public sealed class SeaweedFSValidatorTests
{
    private const string Id = "6a700026b213917a38c380b1";
    private static readonly CurrentUser TestUser = new("user", null);

    [Fact]
    public void Create_instance()
    {
        var body = new CreateSeaweedFSServiceRequestBody(
            "media-1",
            Id,
            new(SeaweedFSMode.Replicated, new(1, Id), Id),
            ["blue"],
            Id,
            new PlacementRequest(Id, Id));

        Check(
            new CreateSeaweedFSServiceRequestValidator(),
            body,
            value => new CreateSeaweedFSServiceRequest(value, Id, TestUser),
            [
                value => value with { ComputeProfileId = null, Placement = null },
                value => value with { Placement = new PlacementRequest(null, null) },
                value => value with { Name = new string('a', 30) },
                value => value with
                {
                    Spec = value.Spec with { Storage = new(SeaweedFSStorage.MaximumSizeGb, Id) }
                },
            ],
            [
                value => value with { Name = "" },
                value => value with { Name = new string('a', 31) },
                value => value with { Name = "Upper" },
                value => value with { Name = "under_score" },
                value => value with { ResourceGroupId = "" },
                value => value with { ResourceGroupId = "invalid" },
                value => value with { Spec = null! },
                value => value with { Spec = value.Spec with { Mode = (SeaweedFSMode)9 } },
                value => value with { Spec = value.Spec with { Mode = SeaweedFSMode.SingleNode } },
                value => value with { Spec = value.Spec with { ExistingPostgresId = "invalid" } },
                value => value with { Spec = value.Spec with { Storage = null! } },
                value => value with { Spec = value.Spec with { Storage = new(0, Id) } },
                value => value with
                {
                    Spec = value.Spec with { Storage = new(SeaweedFSStorage.MaximumSizeGb + 1, Id) }
                },
                value => value with { Spec = value.Spec with { Storage = new(1, "invalid") } },
                value => value with { Tags = null! },
                value => value with { Tags = [""] },
                value => value with { Tags = [new string('t', 31)] },
                value => value with { ComputeProfileId = "invalid" },
                value => value with { Placement = new PlacementRequest("invalid", null) },
                value => value with { Placement = new PlacementRequest(null, "invalid") },
            ]);
        Assert.False(
            new CreateSeaweedFSServiceRequestValidator().Validate(new CreateSeaweedFSServiceRequest(null!, Id, TestUser)).IsValid);
    }

    [Fact]
    public void Update_instance() => Check(
        new UpdateSeaweedFSServiceValidator(),
        new UpdateSeaweedFSServiceRequest(Id, new(1, ["blue"]), Id, TestUser),
        [value => value with { Body = new(1, ImmutableHashSet<string>.Empty) }],
        [
            value => value with { Id = "invalid" },
            value => value with { Body = null! },
            value => value with { Body = new(0, ["blue"]) },
            value => value with { Body = new(1, null!) },
            value => value with { Body = new(1, [""]) },
            value => value with { Body = new(1, [new string('t', 31)]) },
        ]);

    [Fact]
    public void Get_instance() => Check(
        new GetSeaweedFSServiceValidator(),
        new GetSeaweedFSServiceRequest(Id, Id),
        [],
        [value => value with { Id = "invalid" }]);

    [Fact]
    public void Delete_instance() => Check(
        new DeleteSeaweedFSServiceValidator(),
        new DeleteSeaweedFSServiceRequest(Id, 1, Id, TestUser),
        [],
        [value => value with { Id = "invalid" }, value => value with { ExpectedRevision = 0 }]);

    [Fact]
    public void Restore_instance() => Check(
        new RestoreSeaweedFSServiceValidator(),
        new RestoreSeaweedFSServiceRequest(Id, new(1), Id, TestUser),
        [],
        [
            value => value with { Id = "invalid" }, value => value with { Body = null! },
            value => value with { Body = new(0) },
        ]);

    [Fact]
    public void Reveal_administrator_credential() => Check(
        new GetSeaweedFSCredentialsValidator(),
        new GetSeaweedFSCredentialsRequest(Id, Id, TestUser),
        [],
        [value => value with { Id = "invalid" }]);

    [Fact]
    public void List_instances() => Check(
        new ListSeaweedFSValidator(),
        new ListSeaweedFSRequest(Id),
        [
            value => value with { Search = new string('s', 100), ResourceGroupId = Id },
            value => value with { PageNumber = 1_000_000, PageSize = 100 },
        ],
        [
            value => value with { Search = new string('s', 101) },
            value => value with { ResourceGroupId = "invalid" },
            value => value with { PageNumber = 0 },
            value => value with { PageNumber = 1_000_001 },
            value => value with { PageSize = 0 },
            value => value with { PageSize = 101 },
        ]);

    [Fact]
    public void Capacity() => Check(
        new GetSeaweedFSCapacityValidator(),
        new GetSeaweedFSCapacityRequest(SeaweedFSMode.Replicated, 1, Id, true),
        [
            value => value with { Mode = SeaweedFSMode.SingleNode, UsesExistingPostgres = false },
            value => value with { SizeGb = SeaweedFSStorage.MaximumSizeGb },
        ],
        [
            value => value with { Mode = (SeaweedFSMode)9 },
            value => value with { Mode = SeaweedFSMode.SingleNode },
            value => value with { SizeGb = 0 },
            value => value with { SizeGb = SeaweedFSStorage.MaximumSizeGb + 1 },
        ]);

    [Fact]
    public void List_buckets() => Check(
        new ListSeaweedFSBucketsValidator(),
        new ListSeaweedFSBucketsRequest(Id, Id),
        [],
        [value => value with { Id = "invalid" }]);

    [Fact]
    public void Create_bucket() => Check(
        new CreateSeaweedFSBucketValidator(),
        new CreateSeaweedFSBucketRequest(Id, new("app.assets-1"), Id, TestUser),
        [
            value => value with { Body = new("abc") },
            value => value with { Body = new(new string('a', 63)) },
        ],
        [
            value => value with { Id = "invalid" },
            value => value with { Body = null! },
            value => value with { Body = new(null!) },
            value => value with { Body = new("") },
            value => value with { Body = new("ab") },
            value => value with { Body = new(new string('a', 64)) },
            value => value with { Body = new("Upper") },
            value => value with { Body = new("-assets") },
            value => value with { Body = new("assets-") },
            value => value with { Body = new("assets\n") },
            value => value with { Body = new("app..assets") },
            value => value with { Body = new("192.168.0.1") },
            value => value with { Body = new("filemeta") },
            value => value with { Body = new("xn--assets") },
            value => value with { Body = new("assets-s3alias") },
        ]);

    [Fact]
    public void Delete_bucket() => Check(
        new DeleteSeaweedFSBucketValidator(),
        new DeleteSeaweedFSBucketRequest(Id, Id, 1, Id, TestUser),
        [],
        [
            value => value with { Id = "invalid" }, value => value with { BucketId = "invalid" },
            value => value with { ExpectedRevision = 0 },
        ]);

    [Fact]
    public void Restore_bucket() => Check(
        new RestoreSeaweedFSBucketValidator(),
        new RestoreSeaweedFSBucketRequest(Id, Id, new(1), Id, TestUser),
        [],
        [
            value => value with { Id = "invalid" }, value => value with { BucketId = "invalid" },
            value => value with { Body = null! }, value => value with { Body = new(0) },
        ]);

    [Fact]
    public void Rotate_bucket_credential() => Check(
        new RotateSeaweedFSBucketCredentialsValidator(),
        new RotateSeaweedFSBucketCredentialsRequest(Id, Id, new(1), Id, TestUser),
        [],
        [
            value => value with { Id = "invalid" }, value => value with { BucketId = "invalid" },
            value => value with { Body = null! }, value => value with { Body = new(0) },
        ]);

    [Fact]
    public void Reveal_bucket_credential() => Check(
        new GetSeaweedFSBucketCredentialsValidator(),
        new GetSeaweedFSBucketCredentialsRequest(Id, Id, Id, TestUser),
        [],
        [value => value with { Id = "invalid" }, value => value with { BucketId = "invalid" }]);

    private static void Check<T>(
        IValidator<T> validator,
        T accepted,
        Func<T, T>[] acceptedChanges,
        Func<T, T>[] rejectedChanges) => Check(
        validator,
        accepted,
        value => value,
        acceptedChanges,
        rejectedChanges);

    private static void Check<TRequest, T>(
        IValidator<TRequest> validator,
        T accepted,
        Func<T, TRequest> request,
        Func<T, T>[] acceptedChanges,
        Func<T, T>[] rejectedChanges)
    {
        foreach (var change in acceptedChanges.Prepend(value => value))
        {
            var value = change(accepted);
            var result = validator.Validate(request(value));
            Assert.True(result.IsValid, $"{value}: {result}");
        }

        foreach (var change in rejectedChanges)
        {
            var value = change(accepted);
            Assert.False(validator.Validate(request(value)).IsValid, $"Accepted {value}");
        }
    }
}
