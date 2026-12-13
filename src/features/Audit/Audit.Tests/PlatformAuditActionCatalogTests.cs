// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class PlatformAuditActionCatalogTests
{
    [Fact]
    public void Registered_actions_are_listed_and_resolved()
    {
        var catalog = AuditTestData.PlatformCatalog();

        Assert.Equal([AuditTestData.PlatformActionId], catalog.ActionIds);
        Assert.True(catalog.IsRegistered(AuditTestData.PlatformActionId));
        Assert.Equal(["displayName"], catalog.Resolve(AuditTestData.PlatformActionId).ValueFields);
    }

    [Fact]
    public void Platform_and_tenant_actions_are_separate_catalogs()
    {
        var platform = AuditTestData.PlatformCatalog();
        var tenant = AuditTestData.Catalog();

        Assert.False(platform.IsRegistered(AuditTestData.ActionId));
        Assert.False(tenant.IsRegistered(AuditTestData.PlatformActionId));
        var error = Assert.Throws<InvalidOperationException>(() => platform.Resolve(AuditTestData.ActionId));
        Assert.Contains("Platform audit action", error.Message);
    }

    [Fact]
    public void Duplicate_action_and_namespace_prevent_startup()
    {
        var action = new PlatformAuditAction("pole/targets.created", []);

        var error = Assert.Throws<InvalidOperationException>(() => new PlatformAuditActionCatalog(
            [new PlatformAuditActions(
                "pole/targets",
                [action, action]), new PlatformAuditActions("pole/targets", [])]));

        Assert.StartsWith("Invalid platform audit action registrations:", error.Message);
        Assert.Contains("'pole/targets.created' is registered more than once", error.Message);
        Assert.Contains("namespace 'pole/targets' is registered more than once", error.Message);
    }

    [Theory]
    [InlineData("pole/other.created")]
    [InlineData("pole/targets.Created")]
    [InlineData("pole/targets.")]
    public void Action_outside_its_namespace_or_malformed_prevents_startup(string actionId)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new PlatformAuditActionCatalog(
            [new PlatformAuditActions("pole/targets", [new PlatformAuditAction(actionId, [])])]));

        Assert.Contains($"'{actionId}' must be 'pole/targets.'", error.Message);
    }

    [Fact]
    public void Value_field_that_is_not_a_camel_case_path_prevents_startup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new PlatformAuditActionCatalog(
            [new PlatformAuditActions(
                "pole/targets",
                [new PlatformAuditAction("pole/targets.created", ["Kubeconfig"])])]));

        Assert.Contains("not a camelCase path", error.Message);
    }
}
