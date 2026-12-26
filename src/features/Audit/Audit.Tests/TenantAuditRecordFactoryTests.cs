// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;
using Pole.Features.Audit.Domain;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class TenantAuditRecordFactoryTests
{
    private static TenantAuditRecord Create(AppendTenantAuditRecordRequest request) => TenantAuditRecordFactory.Create(
        request,
        AuditTestData.Catalog().Resolve(request.ActionId),
        AuditTestData.Stamp);

    [Fact]
    public void Allowed_fields_keep_values_and_other_fields_keep_only_their_names()
    {
        var record = Create(
            AuditTestData.Request(
            [
                AuditChange.WithValues("image.tag", "1.0", "1.1"),
                AuditChange.Named("environmentVariables"),
            ]));

        Assert.Equal(
            [
                new AuditChangeRecord("image.tag", new AuditChangeValuesRecord("1.0", "1.1")),
                new AuditChangeRecord("environmentVariables", null),
            ],
            record.Changes);
        Assert.Equal(AuditTestData.TenantId, record.TenantId);
        Assert.Equal(AuditTestData.ActionId, record.ActionId);
        Assert.Equal(AuditRecordVisibility.ResourceReaders, record.Visibility);
        Assert.Equal(AuditTestData.Stamp.ExpiresAtUtc, record.ExpiresAtUtc);
        Assert.Equal(new UserAuditActorRecord("user-1", "user@example.test"), record.Actor);
    }

    [Fact]
    public void Action_visibility_is_stored_with_the_record()
    {
        var record = Create(AuditTestData.Request(actionId: AuditTestData.SecretActionId));

        Assert.Equal(AuditRecordVisibility.Administrators, record.Visibility);
    }

    [Fact]
    public void Value_for_a_field_the_action_does_not_allow_is_rejected()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Create(
            AuditTestData.Request([AuditChange.WithValues("environmentVariables", null, "SECRET=marker")])));

        Assert.Contains("does not allow values for field 'environmentVariables'", error.Message);
        Assert.DoesNotContain("marker", error.Message);
    }

    [Fact]
    public void Too_long_allowed_value_is_reduced_to_the_field_name()
    {
        var record = Create(AuditTestData.Request([AuditChange.WithValues("image.tag", "1.0", new string('a', 513))]));

        Assert.Equal([new AuditChangeRecord("image.tag", null)], record.Changes);
    }

    [Fact]
    public void Long_display_text_is_shortened_without_blocking_the_change()
    {
        var record = Create(
            AuditTestData.Request(
                subjects: [AuditTestData.Subject() with { Name = new string('n', 300) }],
                actor: new AuditUserActor("user-1", new string('e', 300))));

        var name = Assert.Single(record.Subjects).Name;
        Assert.Equal(256, name.Length);
        Assert.EndsWith("…", name);
        Assert.Equal(256, Assert.IsType<UserAuditActorRecord>(record.Actor).Email!.Length);
    }

    [Fact]
    public void Shortening_does_not_split_a_surrogate_pair()
    {
        var name = new string('n', 254) + "😀" + "tail";

        var stored = Assert.Single(
                Create(AuditTestData.Request(subjects: [AuditTestData.Subject() with { Name = name }])).Subjects)
            .Name;

        Assert.Equal(new string('n', 254) + "…", stored);
    }

    [Fact]
    public void Subjects_keep_their_order_and_group_ids()
    {
        var second = new AuditSubject("pole/other", "507f1f77bcf86cd799439014", "cache", null);

        var record = Create(AuditTestData.Request(subjects: [AuditTestData.Subject(), second]));

        Assert.Equal(
            [
                new AuditSubjectRecord(
                    "pole/test-resource",
                    "507f1f77bcf86cd799439012",
                    "orders",
                    "507f1f77bcf86cd799439013",
                    null),
                new AuditSubjectRecord("pole/other", "507f1f77bcf86cd799439014", "cache", null, null),
            ],
            record.Subjects);
    }

    [Fact]
    public void Missing_too_many_or_repeated_subjects_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => Create(AuditTestData.Request(subjects: [])));
        Assert.Throws<InvalidOperationException>(() => Create(
            AuditTestData.Request(
                subjects: Enumerable.Range(0, 9).Select(index => AuditTestData.Subject($"id-{index}")).ToArray())));
        Assert.Throws<InvalidOperationException>(() => Create(
            AuditTestData.Request(subjects: [AuditTestData.Subject(), AuditTestData.Subject()])));
        Assert.Throws<InvalidOperationException>(() => Create(
            AuditTestData.Request(subjects: [AuditTestData.Subject() with { Type = "WebService" }])));
    }

    [Fact]
    public void Additional_groups_are_stored_without_the_primary_group_or_repeats()
    {
        const string other = "507f1f77bcf86cd799439015";
        var subject = AuditTestData.Subject();

        var stored = Assert.Single(
            Create(
                    AuditTestData.Request(
                        subjects:
                        [
                            subject with { AdditionalResourceGroupIds = [other, subject.ResourceGroupId!, other] }
                        ]))
                .Subjects);
        var sameGroup = Assert.Single(
            Create(
                    AuditTestData.Request(
                        subjects: [subject with { AdditionalResourceGroupIds = [subject.ResourceGroupId!] }]))
                .Subjects);

        Assert.Equal([other], stored.AdditionalResourceGroupIds!);
        Assert.Null(sameGroup.AdditionalResourceGroupIds);
    }

    [Fact]
    public void Additional_groups_without_a_primary_group_or_with_a_malformed_id_are_rejected()
    {
        var subject = AuditTestData.Subject();

        Assert.Throws<InvalidOperationException>(() => Create(
            AuditTestData.Request(
                subjects:
                [
                    subject with { ResourceGroupId = null, AdditionalResourceGroupIds = ["507f1f77bcf86cd799439015"] }
                ])));
        Assert.Throws<InvalidOperationException>(() => Create(
            AuditTestData.Request(subjects: [subject with { AdditionalResourceGroupIds = [" "] }])));
    }

    [Fact]
    public void Repeated_or_malformed_changes_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => Create(
            AuditTestData.Request([AuditChange.Named("replicas"), AuditChange.Named("replicas")])));
        Assert.Throws<InvalidOperationException>(() => Create(AuditTestData.Request([AuditChange.Named("Replicas")])));
        Assert.Throws<InvalidOperationException>(() => Create(
            AuditTestData.Request(
                Enumerable.Range(0, 65).Select(index => AuditChange.Named($"field{index}")).ToArray())));
    }

    [Fact]
    public void Every_actor_kind_is_stored_without_provider_specific_data()
    {
        var requester = new AuditUserActor("user-2", null);

        Assert.Equal(
            new CredentialAuditActorRecord("pole/web-service-deployment-token", "token-1", "ci"),
            Create(
                    AuditTestData.Request(
                        actor: new AuditCredentialActor("pole/web-service-deployment-token", "token-1", "ci")))
                .Actor);
        Assert.Equal(
            new AutomationAuditActorRecord(
                "pole/gitops-source",
                "source-1",
                "run-1",
                new UserAuditActorRecord("user-2", null)),
            Create(
                    AuditTestData.Request(
                        actor: new AuditAutomationActor("pole/gitops-source", "source-1", "run-1", requester)))
                .Actor);
        Assert.Equal(
            new SystemAuditActorRecord("pole/users"),
            Create(AuditTestData.Request(actor: new AuditSystemActor("pole/users"))).Actor);
    }

    [Fact]
    public void Malformed_actors_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Create(AuditTestData.Request(actor: new AuditUserActor(" ", null))));
        Assert.Throws<InvalidOperationException>(() =>
            Create(AuditTestData.Request(actor: new AuditCredentialActor("token", "token-1", "ci"))));
        Assert.Throws<InvalidOperationException>(() =>
            Create(AuditTestData.Request(actor: new AuditAutomationActor("pole/gitops-source", "", null, null))));
        Assert.Throws<InvalidOperationException>(() =>
            Create(AuditTestData.Request(actor: new AuditSystemActor("Users"))));
    }

    [Fact]
    public void Blank_email_is_stored_as_missing()
    {
        var record = Create(AuditTestData.Request(actor: new AuditUserActor("user-1", " ")));

        Assert.Equal(new UserAuditActorRecord("user-1", null), record.Actor);
    }
}
