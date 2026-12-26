// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using k8s.Models;
using Pole.Testing.Kubernetes;
using Xunit;

namespace Pole.Testing.Tests;

public sealed class OwnedTestNamespaceTests
{
    private const string Name = "pole-worktree-run-k8s-abcdef";
    private const string Uid = "namespace-uid";
    private const string Location = "on target 'default'";
    private static readonly TestRunIdentity Identity = new("worktree", "run");

    private readonly FakeKubernetesApi _api = new();

    [Fact]
    public async Task Owned_namespace_is_deleted_with_uid_precondition_then_pods_are_expedited_before_waiting()
    {
        _api.Seed(Owned());
        using var client = _api.CreateClient();
        var expedited = _api.Gate(
            request => request.Is("deletecollection", "pods"),
            FakeKubernetesGatePoint.AfterHandling);

        var deletion = OwnedTestNamespace.DeleteAsync(client, Name, Uid, Identity, Location, TimeSpan.FromSeconds(30));
        await expedited.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(_api.Get<V1Namespace>(null, Name)?.Metadata.DeletionTimestamp);
        var poll = _api.Gate(request => request.Is("get", "namespaces", Name));
        expedited.Release();
        await poll.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        _api.CompleteNamespaceDeletion(Name);
        poll.Release();
        await deletion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                $"get /api/v1/namespaces/{Name}",
                $"delete /api/v1/namespaces/{Name}",
                $"deletecollection /api/v1/namespaces/{Name}/pods",
                $"get /api/v1/namespaces/{Name}",
            ],
            _api.Requests.Select(request => request.ToString()));
        Assert.Equal(Uid, _api.Requests[1].Json!["preconditions"]!["uid"]!.GetValue<string>());
        Assert.Equal(0, _api.Requests[2].Json!["gracePeriodSeconds"]!.GetValue<int>());
        Assert.Equal("0", _api.Requests[2].QueryValue("gracePeriodSeconds"));
        Assert.Equal(HttpStatusCode.NotFound, _api.Requests[3].ResponseStatus);
    }

    [Fact]
    public async Task Requesting_deletion_does_not_wait_for_the_namespace_to_disappear()
    {
        _api.Seed(Owned());
        using var client = _api.CreateClient();

        Assert.True(await OwnedTestNamespace.RequestDeletionAsync(client, Name, Uid, Identity, Location));

        Assert.Equal(
            [
                $"get /api/v1/namespaces/{Name}",
                $"delete /api/v1/namespaces/{Name}",
                $"deletecollection /api/v1/namespaces/{Name}/pods",
            ],
            _api.Requests.Select(request => request.ToString()));
        Assert.NotNull(_api.Get<V1Namespace>(null, Name)?.Metadata.DeletionTimestamp);
    }

    [Theory]
    [InlineData("other-uid", TestRunIdentity.OwnerLabel, TestRunIdentity.Owner)]
    [InlineData(Uid, TestRunIdentity.OwnerLabel, "someone-else")]
    [InlineData(Uid, TestRunIdentity.WorktreeLabel, "other-worktree")]
    [InlineData(Uid, TestRunIdentity.RunLabel, "other-run")]
    public async Task Namespace_with_changed_uid_or_ownership_is_refused_without_any_deletion(
        string uid,
        string label,
        string value)
    {
        var existing = Owned();
        existing.Metadata.Uid = uid;
        existing.Metadata.Labels[label] = value;
        _api.Seed(existing);
        using var client = _api.CreateClient();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OwnedTestNamespace.DeleteAsync(
            client,
            Name,
            Uid,
            Identity,
            Location,
            TimeSpan.FromSeconds(30)));

        Assert.Contains("Refusing to delete namespace", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_api.Requests, request => request.Method == "DELETE");
        Assert.Null(_api.Get<V1Namespace>(null, Name)!.Metadata.DeletionTimestamp);
    }

    [Fact]
    public async Task Missing_namespace_needs_no_cleanup()
    {
        using var client = _api.CreateClient();

        await OwnedTestNamespace.DeleteAsync(client, Name, Uid, Identity, Location, TimeSpan.FromSeconds(30));

        Assert.Equal([$"get /api/v1/namespaces/{Name}"], _api.Requests.Select(request => request.ToString()));
    }

    [Fact]
    public async Task Namespace_that_never_disappears_times_out_with_its_location()
    {
        _api.Seed(Owned());
        using var client = _api.CreateClient();

        var error = await Assert.ThrowsAsync<TimeoutException>(() => OwnedTestNamespace.DeleteAsync(
            client,
            Name,
            Uid,
            Identity,
            Location,
            TimeSpan.FromSeconds(2)));

        Assert.Contains(
            $"'{Name}' on target 'default' was not deleted within 2 seconds",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Requested_deletion_expedites_pods_once_and_only_after_the_namespace_is_terminating()
    {
        _api.Seed(Owned());
        using var client = _api.CreateClient();
        var active = _api.Gate(request => request.Is("get", "namespaces", Name), FakeKubernetesGatePoint.AfterHandling);

        var waiting = OwnedTestNamespace.WaitForRequestedDeletionAsync(
            client,
            Name,
            Uid,
            Identity,
            Location,
            TimeSpan.FromSeconds(30));
        await active.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        // The product under test requests the deletion after the first read saw an active namespace.
        _api.Delete<V1Namespace>(null, Name);
        var expedited = _api.Gate(
            request => request.Is("deletecollection", "pods"),
            FakeKubernetesGatePoint.AfterHandling);
        active.Release();
        await expedited.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        var poll = _api.Gate(request => request.Is("get", "namespaces", Name));
        expedited.Release();
        await poll.Reached.WaitAsync(TimeSpan.FromSeconds(10));
        _api.CompleteNamespaceDeletion(Name);
        poll.Release();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                $"get /api/v1/namespaces/{Name}",
                $"get /api/v1/namespaces/{Name}",
                $"deletecollection /api/v1/namespaces/{Name}/pods",
                $"get /api/v1/namespaces/{Name}",
            ],
            _api.Requests.Select(request => request.ToString()));
    }

    [Fact]
    public async Task Requested_deletion_refuses_a_namespace_whose_ownership_changed()
    {
        var existing = Owned();
        existing.Metadata.Labels[TestRunIdentity.RunLabel] = "other-run";
        _api.Seed(existing);
        _api.Delete<V1Namespace>(null, Name);
        using var client = _api.CreateClient();

        await Assert.ThrowsAsync<InvalidOperationException>(() => OwnedTestNamespace.WaitForRequestedDeletionAsync(
            client,
            Name,
            Uid,
            Identity,
            Location,
            TimeSpan.FromSeconds(30)));

        Assert.DoesNotContain(_api.Requests, request => request.Method == "DELETE");
    }

    private static V1Namespace Owned() => new()
    {
        ApiVersion = "v1",
        Kind = "Namespace",
        Metadata = new V1ObjectMeta
        {
            Name = Name,
            Uid = Uid,
            Labels = new Dictionary<string, string>(Identity.NamespaceLabels, StringComparer.Ordinal),
        },
        Status = new V1NamespaceStatus { Phase = "Active" },
    };
}
