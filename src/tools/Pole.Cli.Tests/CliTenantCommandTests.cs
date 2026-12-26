// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Cli.Api;
using Xunit;
using static Pole.Cli.Tests.CliTestHost;

namespace Pole.Cli.Tests;

public sealed class CliTenantCommandTests : IDisposable
{
    private static readonly TenantDto Acme = new("tenant-1", "Acme", "Owner", true);
    private static readonly TenantDto Beta = new("tenant-2", "Beta", "Viewer", false);
    private static readonly TenantDto SecondAcme = new("tenant-3", "acme ", "Member", false);

    private readonly CliTestHost cli = new();

    public void Dispose() => cli.Dispose();

    [Theory]
    [InlineData("tenant-2", "Active tenant: Beta.")]
    [InlineData(null, "Selected tenant: Acme.")]
    public async Task Login_names_the_known_or_the_only_tenant(string? active, string expected)
    {
        cli.Tenants = active is null ? [Acme] : [Acme, Beta];
        await cli.SignInAsync(active);

        Assert.Equal(0, await cli.RunAsync(null, ["login"]));

        Assert.Equal(Lines($"Signed in to https://pole.example. {expected}"), cli.Output.ToString());
        Assert.Equal(active ?? "tenant-1", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task Login_asks_for_one_of_several_tenants_in_a_terminal()
    {
        cli.Tenants = [Acme, Beta];
        await cli.SignInAsync();

        Assert.Equal(0, await cli.RunAsync("2\n", ["login"]));

        Assert.Equal(Lines("Select a tenant:", "1. Acme", "2. Beta") + "Tenant number: ", cli.Error.ToString());
        Assert.Equal(Lines("Signed in to https://pole.example. Selected tenant: Beta."), cli.Output.ToString());
        Assert.Equal("tenant-2", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task Login_without_a_terminal_lists_the_tenants_and_still_succeeds()
    {
        cli.Tenants = [Acme, Beta];
        await cli.SignInAsync();

        Assert.Equal(0, await cli.RunAsync(null, ["login"]));

        Assert.Equal(
            Lines(
                "Signed in to https://pole.example. No tenant is selected. Your tenants:",
                "- Acme",
                "- Beta",
                "Run 'pole tenant select <name>'."),
            cli.Error.ToString());
        Assert.Null(await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task Login_keeps_the_sign_in_when_no_tenant_is_chosen()
    {
        cli.Tenants = [Acme, Beta];
        await cli.SignInAsync();

        Assert.Equal(0, await cli.RunAsync("\n", ["login"]));

        Assert.EndsWith(Lines("Nothing was selected."), cli.Error.ToString());
        Assert.Equal(
            Lines("Signed in to https://pole.example. No tenant is selected. Run 'pole tenant select'."),
            cli.Output.ToString());
        Assert.Null(await cli.ActiveTenantAsync());
    }

    [Theory]
    [InlineData("tenant-1", "Acme")]
    [InlineData(null, "not selected")]
    [InlineData("tenant-gone", "not selected")]
    public async Task Status_names_the_active_tenant(string? active, string expected)
    {
        await cli.SignInAsync(active);

        Assert.Equal(0, await cli.RunAsync(null, ["status"]));

        Assert.Equal(
            Lines("Server: https://pole.example", "Authentication: signed in", $"Active tenant: {expected}"),
            cli.Output.ToString());
    }

    [Fact]
    public async Task List_shows_an_id_only_for_names_that_look_the_same()
    {
        cli.Tenants = [Acme, Beta, SecondAcme];
        await cli.SignInAsync("tenant-2");

        Assert.Equal(0, await cli.RunAsync(null, ["tenant", "list"]));

        Assert.Equal(
            Lines("  Acme (ID tenant-1)\tOwner", "* Beta\tViewer", "  acme  (ID tenant-3)\tMember"),
            cli.Output.ToString());
    }

    [Theory]
    [InlineData("Acme\ufe0f")]
    [InlineData("Ac\u034fme")]
    [InlineData("Acme\u3164")]
    [InlineData("\u2800Acme")]
    [InlineData("Acme\uffa0")]
    [InlineData("Ac me")]
    [InlineData("\uff21cme")]
    public async Task Names_that_differ_only_in_what_nobody_sees_show_their_ids(string name)
    {
        cli.Tenants = [Acme, Beta with { Name = name }];
        await cli.SignInAsync();

        Assert.Equal(0, await cli.RunAsync(null, ["tenant", "list"]));

        Assert.Equal(
            Lines("  Acme (ID tenant-1)\tOwner", $"  {name} (ID tenant-2)\tViewer"),
            cli.Output.ToString());
    }

    [Theory]
    [InlineData("Bob\u00b4s", "Bob \u0301s")]
    [InlineData("Ren\u00e9", "Rene\u034f\u0301")]
    public async Task Accents_that_are_encoded_differently_look_the_same(string first, string second)
    {
        cli.Tenants = [Acme with { Name = first }, Beta with { Name = second }];
        await cli.SignInAsync();

        Assert.Equal(0, await cli.RunAsync(null, ["tenant", "list"]));

        Assert.Equal(
            Lines($"  {first} (ID tenant-1)\tOwner", $"  {second} (ID tenant-2)\tViewer"),
            cli.Output.ToString());
    }

    [Theory]
    [InlineData("\u3164", "  \u3164 (ID tenant-1)\tOwner")]
    [InlineData("Heart \u2764\ufe0f", "  Heart \u2764\ufe0f\tOwner")]
    public async Task Only_a_name_without_any_visible_character_needs_its_id(string name, string expected)
    {
        cli.Tenants = [Acme with { Name = name }];
        await cli.SignInAsync();

        Assert.Equal(0, await cli.RunAsync(null, ["tenant", "list"]));

        Assert.Equal(Lines(expected), cli.Output.ToString());
    }

    [Fact]
    public async Task Select_without_a_name_offers_a_list_in_a_terminal()
    {
        cli.Tenants = [Acme, Beta];
        await cli.SignInAsync("tenant-1");

        Assert.Equal(0, await cli.RunAsync("2\n", ["tenant", "select"]));

        Assert.Equal(Lines("Select a tenant:", "1. Acme", "2. Beta") + "Tenant number: ", cli.Error.ToString());
        Assert.Equal(Lines("Active tenant: Beta."), cli.Output.ToString());
        Assert.Equal("tenant-2", await cli.ActiveTenantAsync());
    }

    [Theory]
    [InlineData("0\n")]
    [InlineData("3\n")]
    [InlineData("Beta\n")]
    [InlineData("")]
    public async Task A_wrong_answer_selects_nothing_and_keeps_the_saved_tenant(string typed)
    {
        cli.Tenants = [Acme, Beta];
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(typed, ["tenant", "select"]));

        Assert.EndsWith(Lines("Nothing was selected."), cli.Error.ToString());
        Assert.Equal("tenant-1", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task Select_without_a_name_and_without_a_terminal_prints_the_choices_and_fails()
    {
        cli.Tenants = [Acme, Beta];
        await cli.SignInAsync();

        Assert.Equal(1, await cli.RunAsync(null, ["tenant", "select"]));

        Assert.Equal(
            Lines("Several tenants are available:", "- Acme", "- Beta", "Run 'pole tenant select <name>'."),
            cli.Error.ToString());
        Assert.Null(await cli.ActiveTenantAsync());
    }

    [Theory]
    [InlineData("select")]
    [InlineData("select", "Acme")]
    [InlineData("select", "tenant-1")]
    [InlineData("select", "--id", "tenant-1")]
    public async Task The_only_tenant_is_selected_by_nothing_its_name_or_its_id(params string[] arguments)
    {
        await cli.SignInAsync();

        Assert.Equal(0, await cli.RunAsync(null, ["tenant", .. arguments]));

        Assert.Equal(Lines("Active tenant: Acme."), cli.Output.ToString());
        Assert.Equal("tenant-1", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task Equal_names_are_listed_with_their_ids_and_never_chosen()
    {
        cli.Tenants = [Acme, Acme with { Id = "tenant-4" }];
        await cli.SignInAsync();

        Assert.Equal(1, await cli.RunAsync(null, ["tenant", "select", "Acme"]));

        Assert.Equal(
            Lines(
                "More than one tenant matches 'Acme':",
                "- Acme (ID tenant-1)",
                "- Acme (ID tenant-4)",
                "Run 'pole tenant select --id <id>'."),
            cli.Error.ToString());
        Assert.Null(await cli.ActiveTenantAsync());

        Assert.Equal(0, await cli.RunAsync("2\n", ["tenant", "select", "Acme"]));
        Assert.Contains(Lines("More than one tenant matches 'Acme':", "1. Acme (ID tenant-1)"), cli.Error.ToString());
        Assert.Equal("tenant-4", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task An_id_that_is_also_the_name_of_another_tenant_needs_the_id_option()
    {
        cli.Tenants = [Acme, new TenantDto("tenant-5", "tenant-1", "Member", false)];
        await cli.SignInAsync();

        Assert.Equal(1, await cli.RunAsync(null, ["tenant", "select", "tenant-1"]));

        Assert.Equal(
            Lines(
                "More than one tenant matches 'tenant-1':",
                "- Acme (ID tenant-1)",
                "- tenant-1 (ID tenant-5)",
                "Run 'pole tenant select --id <id>'."),
            cli.Error.ToString());
        Assert.Null(await cli.ActiveTenantAsync());

        Assert.Equal(0, await cli.RunAsync(null, ["tenant", "select", "--id", "tenant-1"]));
        Assert.Equal(Lines("Active tenant: Acme."), cli.Output.ToString());
    }

    [Theory]
    [InlineData("Nope")]
    [InlineData("--id", "Acme")]
    public async Task An_unknown_tenant_changes_nothing(params string[] selection)
    {
        await cli.SignInAsync("tenant-1");

        Assert.Equal(1, await cli.RunAsync(null, ["tenant", "select", .. selection]));

        Assert.Equal(
            Lines(
                $"Tenant '{selection[^1]}' is not available to this account by exact ID or name.",
                "Run 'pole tenant list' to see your tenants."),
            cli.Error.ToString());
        Assert.Equal("tenant-1", await cli.ActiveTenantAsync());
    }

    [Fact]
    public async Task A_name_that_cannot_be_printed_is_made_safe_and_gets_its_id()
    {
        cli.Tenants = [Beta, new TenantDto("tenant-6", "Ac\u001b[2Jme\u202e", "Owner", false)];
        await cli.SignInAsync();

        Assert.Equal(1, await cli.RunAsync(null, ["tenant", "select"]));

        Assert.Equal(
            Lines(
                "Several tenants are available:",
                "- Beta",
                "- Ac?[2Jme? (ID tenant-6)",
                "Run 'pole tenant select <name>', or 'pole tenant select --id <id>' where an ID is shown."),
            cli.Error.ToString());
    }

    [Theory]
    [InlineData("tenant", "list")]
    [InlineData("tenant", "select")]
    [InlineData("forward")]
    public async Task Without_a_saved_server_the_command_says_how_to_sign_in(params string[] arguments)
    {
        Assert.Equal(1, await cli.RunAsync(null, arguments));

        Assert.Equal(
            Lines("No Pole server is saved. Run 'pole login --server <url>' first."),
            cli.Error.ToString());
    }

    [Theory]
    [InlineData("tenant", "select", "--id")]
    [InlineData("tenant", "select", " ")]
    [InlineData("tenant")]
    [InlineData("forward", "redis")]
    [InlineData("forward", "redis/")]
    [InlineData("forward", "--endpoint", "Redis")]
    [InlineData("forward", "--deployment", "deployment-1")]
    [InlineData("forward", "--local-port", "70000")]
    public async Task Wrong_arguments_print_the_usage(params string[] arguments)
    {
        Assert.Equal(2, await cli.RunAsync(null, arguments));

        Assert.StartsWith("Usage: pole login", cli.Error.ToString());
        Assert.Empty(cli.Requests);
    }
}
