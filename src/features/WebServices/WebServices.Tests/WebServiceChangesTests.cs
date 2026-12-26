// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Bson;
using Pole.Features.SourceBuilds.Contracts;
using Pole.Features.WebServices.Application.Auditing;
using Pole.Features.WebServices.Application.Changes;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Domain;
using Xunit;

namespace Pole.Features.WebServices.Tests;

public sealed class WebServiceChangesTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(50)]
    public void Pages_give_every_change_once_and_newest_first(int pageSize)
    {
        for (var seed = 0; seed < 40; seed++)
        {
            var (releases, builds) = History(new Random(seed));

            var rows = ReadAll(releases, builds, pageSize);

            var released = releases.Select(WebServiceChanges.BuildId).OfType<string>().ToHashSet();
            var expected = releases.Select(item => item.Id)
                .Concat(builds.Where(item => !released.Contains(item.Id)).Select(item => item.Id))
                .Order();
            Assert.Equal(expected, rows.Select(row => row.Release?.Id ?? row.Build!.Id).Order());
            var times = rows.Select(row => row.Release?.RequestedAtUtc ?? row.Build!.CreatedAtUtc).ToArray();
            Assert.Equal(times.OrderDescending(), times);
        }
    }

    [Fact]
    public void A_build_that_gets_its_release_between_two_pages_does_not_disturb_the_next_page()
    {
        var builds = Enumerable.Range(0, 5).Select(index => Build(Start.AddMinutes(-index))).ToArray();
        var first = Page([], builds, null, 2);
        Assert.Equal(builds[..2].Select(item => item.Id), first.Rows.Select(row => row.Build!.Id));

        var release = Release(1, Start.AddMinutes(1), builds[0].Id);
        var second = Page([release], builds, first.Next, 2);

        // The cursor has no release position yet, so the new release comes once more, and never instead of a build.
        Assert.Equal(release.Id, second.Rows[0].Release!.Id);
        var third = Page([release], builds, second.Next, 2);
        Assert.Equal(
            builds[2..].Select(item => item.Id),
            second.Rows.Skip(1).Concat(third.Rows).Select(row => row.Build!.Id));
    }

    [Fact]
    public void A_cursor_keeps_both_positions()
    {
        var build = new SourceBuildPosition(Start, ObjectId.GenerateNewId().ToString());
        foreach (var cursor in new[]
                 {
                     new WebServiceChangeCursor(7, build), new WebServiceChangeCursor(null, build),
                     new WebServiceChangeCursor(7, null),
                 })
        {
            Assert.True(WebServiceChangeCursor.TryParse(cursor.Encode(), out var parsed));
            Assert.Equal(cursor, parsed);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64")]
    [InlineData("MDowOg==")] // 0:0:
    [InlineData("LTE6MDo=")] // -1:0:
    [InlineData("MTowOnh4")] // 1:0:xx
    [InlineData("MTo1Og==")] // 1:5:
    public void A_foreign_cursor_is_refused(string value) =>
        Assert.False(WebServiceChangeCursor.TryParse(value, out _));

    [Fact]
    public void A_change_keeps_the_id_of_its_build_when_the_release_arrives()
    {
        var build = Build(Start);
        var release = Release(1, Start.AddMinutes(1), build.Id);

        var before = WebServiceChanges.ToChange(build);
        var after = WebServiceChanges.ToChange(Service(), release, build, isCurrent: true, managedByGit: false);

        Assert.Equal(before.Id, after.Id);
        Assert.Equal(nameof(WebServiceReleaseAction.SourceBuild), before.Action);
        Assert.Equal("Fix the header", after.Commit!.Title);
        Assert.Null(
            WebServiceChanges.ToChange(Service(), release, null, isCurrent: true, managedByGit: false).Commit!.Title);
    }

    [Fact]
    public void A_stopped_change_names_its_step()
    {
        var failure = new SourceBuildFailure("Code", "Message");
        var built = Build(Start) with { Progress = SourceBuildProgress.Built };
        var failed = Release(1, Start) with { Outcome = WebServiceReleaseOutcome.Failed };
        failed = failed with { Deployment = failed.Deployment with { FailureCode = "ApplyFailed" } };

        Assert.Null(WebServiceChanges.ToChange(built).StoppedAt);
        Assert.Equal(
            WebServiceChangeStep.Build,
            WebServiceChanges.ToChange(built with { Progress = SourceBuildProgress.Failed, Failure = failure })
                .StoppedAt);
        Assert.Equal(
            WebServiceChangeStep.Release,
            WebServiceChanges.ToChange(built with { Failure = failure }).StoppedAt);
        var rollout = WebServiceChanges.ToChange(Service(), failed, null, isCurrent: true, managedByGit: false);
        Assert.Equal(WebServiceChangeStep.Rollout, rollout.StoppedAt);
        Assert.Equal("ApplyFailed", rollout.Failure!.Code);
    }

    [Fact]
    public void The_actor_is_the_one_of_the_audit_record()
    {
        var release = Release(1, Start) with { ActorUserId = "user", ActorEmail = "user@example.com" };

        Assert.Equal(new WebServiceChangeUserDto("user", "user@example.com"), Actor(release));
        Assert.Equal(
            new WebServiceChangeCredentialDto(WebServiceAudit.DeploymentTokenType, "token", "ci"),
            Actor(
                release with
                {
                    ActorUserId = null,
                    Provenance = new ExternalImageTagUpdateProvenance(
                        "pipeline",
                        null,
                        null,
                        null,
                        null,
                        "1.28",
                        "DeploymentToken",
                        "token",
                        "ci"),
                }));
        Assert.Equal(
            new WebServiceChangeAutomationDto(WebServiceAudit.GitOpsSourceType, "source", "run"),
            Actor(
                release with
                {
                    ActorUserId = null,
                    Provenance = new GitOpsReleaseProvenance("source", "run", "abc123", null, "1.28"),
                }));
        Assert.Null(Actor(release with { ActorUserId = null }));

        static WebServiceChangeActorDto? Actor(WebServiceRelease release) => WebServiceChanges
            .ToChange(Service(), release, null, isCurrent: true, managedByGit: false)
            .Actor;
    }

    [Fact]
    public void Rollback_gives_the_reason_that_the_command_would_refuse_for()
    {
        var service = Service() with { ActiveRevision = 5 };
        var release = Release(3, Start) with { Outcome = WebServiceReleaseOutcome.Succeeded };
        var source = WebServiceImageFactory.Pending(ObjectId.GenerateNewId().ToString());

        Assert.Equal(WebServiceRollbackAvailability.Available, Check(service, release));
        Assert.Equal(
            WebServiceRollbackAvailability.CurrentRelease,
            Check(service, release with { ResourceRevision = 5 }));
        Assert.Equal(
            WebServiceRollbackAvailability.ReleaseNotSucceeded,
            Check(service, release with { Outcome = WebServiceReleaseOutcome.Failed }));
        Assert.Equal(
            WebServiceRollbackAvailability.BuiltFromSource,
            Check(service with { Spec = service.Spec with { Image = source } }, release));
        Assert.Equal(
            WebServiceRollbackAvailability.BuiltFromSource,
            Check(service, release with { Spec = release.Spec with { Image = source } }));
        Assert.Equal(
            WebServiceRollbackAvailability.ServiceNotActive,
            Check(service with { Lifecycle = new DeletingWebServiceLifecycle(DateTime.UnixEpoch) }, release));
        Assert.Equal(
            WebServiceRollbackAvailability.NoPublicPort,
            Check(
                service with { Exposure = WebServiceExposure.Create(WebServiceExposureMode.Public) },
                release with
                {
                    Spec = release.Spec with { Config = release.Spec.Config with { PortMappings = [] } },
                }));
        Assert.Equal(
            WebServiceRollbackAvailability.ManagedByGit,
            WebServiceRollback.Check(service, release, managedByGit: true));

        static WebServiceRollbackAvailability Check(WebService service, WebServiceRelease release) =>
            WebServiceRollback.Check(service, release, managedByGit: false);
    }

    private static List<WebServiceChangeRow> ReadAll(
        IReadOnlyList<WebServiceRelease> releases,
        IReadOnlyList<SourceBuildSummary> builds,
        int pageSize)
    {
        var rows = new List<WebServiceChangeRow>();
        WebServiceChangeCursor? after = null;
        for (var page = 0; page < 200; page++)
        {
            var read = Page(releases, builds, after, pageSize);
            Assert.True(read.Rows.Count <= pageSize);
            rows.AddRange(read.Rows);
            if (read.Next is not { } next)
                return rows;
            Assert.NotEqual(after, next);
            after = next;
        }

        throw new InvalidOperationException("The list does not end.");
    }

    /// <summary>What the handler reads from the two histories for one page.</summary>
    private static WebServiceChangeRows Page(
        IReadOnlyList<WebServiceRelease> releases,
        IReadOnlyList<SourceBuildSummary> builds,
        WebServiceChangeCursor? after,
        int pageSize) => WebServiceChanges.Merge(
        releases.Where(item => after?.ReleaseRevision is not { } revision || item.ResourceRevision < revision)
            .Take(pageSize + 1)
            .ToArray(),
        builds.Where(item => after?.Build is not { } position || item.CreatedAtUtc < position.CreatedAtUtc ||
                item.CreatedAtUtc == position.CreatedAtUtc && string.CompareOrdinal(item.Id, position.Id) < 0)
            .Take(pageSize + 1)
            .ToArray(),
        releases.Select(WebServiceChanges.BuildId).OfType<string>().ToHashSet(),
        after,
        pageSize);

    /// <summary>Builds and releases with gaps, long runs of one kind and several events of one moment.</summary>
    private static (WebServiceRelease[] Releases, SourceBuildSummary[] Builds) History(Random random)
    {
        var releases = new List<WebServiceRelease>();
        var builds = new List<SourceBuildSummary>();
        var waiting = new Queue<string>();
        var now = Start;
        for (var step = 0; step < 30; step++)
        {
            now = now.AddSeconds(random.Next(0, 3));
            switch (random.Next(0, 3))
            {
                case 0:
                    builds.Add(Build(now));
                    if (random.Next(0, 2) == 0)
                        waiting.Enqueue(builds[^1].Id);
                    break;
                case 1 when waiting.TryDequeue(out var buildId):
                    releases.Add(Release(releases.Count + 1, now, buildId));
                    break;
                default:
                    releases.Add(Release(releases.Count + 1, now));
                    break;
            }
        }

        return (releases.OrderByDescending(item => item.ResourceRevision).ToArray(),
            builds.OrderByDescending(item => item.CreatedAtUtc)
                .ThenByDescending(item => item.Id, StringComparer.Ordinal)
                .ToArray());
    }

    private static SourceBuildSummary Build(DateTime createdAtUtc) => new(
        ObjectId.GenerateNewId().ToString(),
        "repository",
        "main",
        "abc123",
        "Fix the header",
        "user",
        null,
        SourceBuildProgress.Running,
        "Building",
        null,
        createdAtUtc,
        null,
        null);

    private static WebServiceRelease Release(
        long revision,
        DateTime requestedAtUtc,
        string? buildId = null) => WebServiceReleaseFactory.CreatePending(
        "tenant",
        "service",
        revision,
        buildId is null ? WebServiceReleaseAction.Update : WebServiceReleaseAction.SourceBuild,
        null,
        null,
        Service().Spec,
        new WebServiceReleaseDeployment(
            "deployment",
            "target",
            revision,
            1,
            WebServiceReleaseDeploymentOutcome.Pending,
            null,
            null,
            null),
        null,
        null,
        new WebServiceReleaseFactory.CreateOptions(ObjectId.GenerateNewId().ToString(), requestedAtUtc),
        Service().Exposure,
        buildId is null
            ? null
            : new SourceBuildReleaseProvenance(buildId, "repository", "abc123", "sha256:digest", null, "app:1"));

    private static WebService Service() => WebServiceFactory.Create(
        "api",
        WebServiceTestData.TenantId,
        ObjectId.GenerateNewId().ToString(),
        ObjectId.GenerateNewId().ToString(),
        WebServiceTestData.CreateSpec().ToDomain(),
        WebServiceExposure.Create(),
        WebServiceFactory.DefaultOptions);
}
