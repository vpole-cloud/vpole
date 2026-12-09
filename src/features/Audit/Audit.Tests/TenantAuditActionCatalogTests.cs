// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Features.Audit.Application.Records;
using Pole.Features.Audit.Contracts;
using Xunit;

namespace Pole.Features.Audit.Tests;

public sealed class TenantAuditActionCatalogTests
{
    [Fact]
    public void Registered_actions_are_listed_and_resolved()
    {
        var catalog = AuditTestData.Catalog();

        Assert.Equal(
            [AuditTestData.SecretActionId, AuditTestData.ActionId],
            catalog.ActionIds.Order(StringComparer.Ordinal).ToArray());
        Assert.True(catalog.IsRegistered(AuditTestData.ActionId));
        Assert.False(catalog.IsRegistered("pole/test-resource.unknown"));
    }

    [Fact]
    public void Duplicate_action_id_prevents_startup()
    {
        var action = new TenantAuditAction("pole/orders.created", AuditVisibility.ResourceReaders, []);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new TenantAuditActionCatalog([new TenantAuditActions("pole/orders", [action, action])]));

        Assert.Contains("'pole/orders.created' is registered more than once", error.Message);
    }

    [Fact]
    public void Namespace_registered_by_two_owners_prevents_startup()
    {
        var first = new TenantAuditActions(
            "pole/orders",
            [new TenantAuditAction("pole/orders.created", AuditVisibility.ResourceReaders, [])]);
        var second = new TenantAuditActions(
            "pole/orders",
            [new TenantAuditAction("pole/orders.deleted", AuditVisibility.ResourceReaders, [])]);

        var error = Assert.Throws<InvalidOperationException>(() => new TenantAuditActionCatalog([first, second]));

        Assert.Contains("namespace 'pole/orders' is registered more than once", error.Message);
    }

    [Theory]
    [InlineData("pole/invoices.created")]
    [InlineData("pole/orders-created")]
    [InlineData("pole/orders.")]
    [InlineData("pole/orders.Created")]
    [InlineData("pole/orders.created.twice")]
    public void Action_outside_its_owner_namespace_prevents_startup(string actionId)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new TenantAuditActionCatalog(
            [
                new TenantAuditActions(
                    "pole/orders",
                    [new TenantAuditAction(actionId, AuditVisibility.ResourceReaders, [])]),
            ]));

        Assert.Contains($"'{actionId}' must be 'pole/orders.'", error.Message);
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("Pole/orders")]
    [InlineData("pole//orders")]
    public void Malformed_namespace_prevents_startup(string ns)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new TenantAuditActionCatalog([new TenantAuditActions(ns, [])]));

        Assert.Contains($"namespace '{ns}' must contain lowercase path segments", error.Message);
    }

    [Theory]
    [InlineData("Image")]
    [InlineData("image..tag")]
    [InlineData("environment_variables")]
    public void Invalid_value_field_prevents_startup(string field)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new TenantAuditActionCatalog(
            [
                new TenantAuditActions(
                    "pole/orders",
                    [new TenantAuditAction("pole/orders.updated", AuditVisibility.ResourceReaders, [field])]),
            ]));

        Assert.Contains("not a camelCase path", error.Message);
    }

    [Fact]
    public void Unregistered_action_is_rejected_before_writing()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            AuditTestData.Catalog().Resolve("pole/test-resource.unknown"));

        Assert.Contains("is not registered", error.Message);
    }
}
