// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Core.Multitenancy;
using Pole.Features.Tenants.Application.Common;
using Pole.Features.Tenants.Application.Endpoints.Invitations;
using Pole.Features.Tenants.Application.Endpoints.Members;
using Pole.ASP.Helpers;
using Pole.Features.Tenants.Application.Invitations;
using Xunit;

namespace Pole.Tests.Integration.Tenants;

public sealed class TenantInvitationValidationTests
{
    private const string TenantId = "507f1f77bcf86cd799439011";

    private const string ValidInvitationId = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    public static TheoryData<string, bool> InvitationIds =>
        new()
        {
            { ValidInvitationId, true },
            { "", false },
            { ValidInvitationId.ToLowerInvariant(), false },
            { ValidInvitationId[..^1], false },
            { ValidInvitationId + "A", false },
            { ValidInvitationId + "\n", false },
        };

    [Theory]
    [MemberData(nameof(InvitationIds))]
    public void AllManagementValidatorsRequireTheSameCanonicalInvitationId(string id, bool valid)
    {
        Assert.Equal(64, ValidInvitationId.Length);
        var actor = new CurrentUser("actor", null);
        var body = new InvitationRevisionBody(1);
        Assert.Equal(
            valid,
            new RevokeTenantInvitationValidator().Validate(new RevokeTenantInvitationRequest(TenantId, id, body, actor))
                .IsValid);
        Assert.Equal(
            valid,
            new ResendTenantInvitationValidator().Validate(new ResendTenantInvitationRequest(TenantId, id, body, actor))
                .IsValid);
        Assert.Equal(
            valid,
            new UpdateTenantInvitationValidator().Validate(
                    new UpdateTenantInvitationRequest(
                        TenantId,
                        id,
                        new UpdateTenantInvitationBody(TenantRole.Member, [], 1),
                        actor))
                .IsValid);
    }

    public static TheoryData<string, TenantRole?, TenantMemberGroupRoleDto[]?, bool> AssignedRoles
    {
        get
        {
            const string group = "66b00000000000000000000a";
            const string other = "66b00000000000000000000b";
            return new TheoryData<string, TenantRole?, TenantMemberGroupRoleDto[]?, bool>
            {
                { "tenant-wide", TenantRole.Owner, [], true },
                { "group only", null, [new(group, TenantRole.Admin)], true },
                { "both", TenantRole.Viewer, [new(group, TenantRole.Member), new(other, TenantRole.Viewer)], true },
                { "no role", null, [], false },
                { "null groups", TenantRole.Viewer, null, false },
                { "unknown role", (TenantRole)9, [], false },
                { "owner of a group", null, [new(group, TenantRole.Owner)], false },
                { "unknown group role", null, [new(group, (TenantRole)9)], false },
                {
                    "same group twice", null,
                    [new(group, TenantRole.Viewer), new(group.ToUpperInvariant(), TenantRole.Admin)], false
                },
                { "malformed group", null, [new("group", TenantRole.Viewer)], false },
                { "null entry", TenantRole.Viewer, [null!], false },
                {
                    "too many groups",
                    TenantRole.Viewer,
                    [
                        .. Enumerable.Range(0, 101)
                            .Select(index => new TenantMemberGroupRoleDto($"{index:x24}", TenantRole.Viewer))
                    ],
                    false
                },
            };
        }
    }

    /// <summary>Every body that assigns roles has the same rules, and the domain accepts what they accept.</summary>
    [Theory]
    [MemberData(nameof(AssignedRoles))]
    public void AllRoleBodiesRequireAValidAssignment(
        string name,
        TenantRole? role,
        TenantMemberGroupRoleDto[]? groups,
        bool valid)
    {
        var actor = new CurrentUser("actor", null);
        var update = new UpdateTenantMemberRequestBody(role, groups!, 1);
        Assert.True(
            valid == new UpdateTenantMemberValidator()
                .Validate(new UpdateTenantMemberRequest(TenantId, TenantId, update, actor))
                .IsValid,
            name);
        Assert.True(
            valid == new CreateTenantInvitationValidator().Validate(
                    new CreateTenantInvitationRequest(
                        TenantId,
                        new CreateTenantInvitationBody("new@example.test", role, groups!),
                        actor))
                .IsValid,
            name);
        Assert.True(
            valid == new UpdateTenantInvitationValidator().Validate(
                    new UpdateTenantInvitationRequest(
                        TenantId,
                        ValidInvitationId,
                        new UpdateTenantInvitationBody(role, groups!, 1),
                        actor))
                .IsValid,
            name);
        if (valid)
            Assert.Equal(groups!.Length, update.ToAssignment().ResourceGroupRoles.Count);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789ABCDE_-", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789ABCDE_+", false)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789ABCDE_-\n", false)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789ABCDE_", false)]
    public void AllPublicValidatorsRequireTheSameBase64UrlToken(string token, bool valid)
    {
        var body = new InvitationTokenBody(token);
        Assert.Equal(
            valid,
            new PreviewTenantInvitationValidator().Validate(new PreviewTenantInvitationRequest(body)).IsValid);
        Assert.Equal(
            valid,
            new StartInvitationOnboardingValidator().Validate(new StartInvitationOnboardingRequest(body)).IsValid);
        var accept = new AcceptTenantInvitationRequest(
            body,
            new("subject"),
            new("invited@example.test"),
            new("true"),
            default,
            default);
        Assert.Equal(valid, new AcceptTenantInvitationValidator().Validate(accept).IsValid);
    }
}
