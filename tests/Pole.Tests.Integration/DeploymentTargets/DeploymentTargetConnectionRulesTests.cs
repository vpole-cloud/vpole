// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Pole.Features.DeploymentTargets.Application.Common;
using Pole.Features.DeploymentTargets.Contracts;
using Xunit;

namespace Pole.Tests.Integration.DeploymentTargets;

public sealed class DeploymentTargetConnectionRulesTests
{
    private const int Port = 9000;

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("::ffff:1.1.1.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2a00:1450:4001:80b::200e")]
    public void Public_address_is_allowed_with_every_port(string address)
    {
        Assert.True(Allows(address, null));
        Assert.True(DeploymentTargetConnectionRules.Allows(IPAddress.Parse(address), 1, null));
    }

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.0/24")]
    [InlineData("100.64.0.5", "100.64.0.0/10")]
    [InlineData("172.16.0.5", "172.16.0.5/32")]
    [InlineData("192.0.2.5", "192.0.2.0/24")]
    [InlineData("192.168.0.5", "192.168.0.0/16")]
    [InlineData("198.18.0.5", "198.18.0.0/15")]
    [InlineData("240.0.0.5", "240.0.0.0/4")]
    [InlineData("168.63.129.16", "168.63.129.16/32")]
    [InlineData("::ffff:10.0.0.5", "10.0.0.0/24")]
    [InlineData("fd00::5", "fd00::/64")]
    [InlineData("2001:db8::5", "2001:db8::/64")]
    [InlineData("3fff::5", "3fff::/64")]
    [InlineData("2001::5", "2001::/32")]
    [InlineData("2002:a00:5::1", "2002:a00:5::/48")]
    public void Other_address_needs_its_range_and_port(string address, string range)
    {
        Assert.False(Allows(address, null));
        Assert.False(Allows(address, Cidr("203.0.113.0/24")));
        Assert.False(Allows(address, new DeploymentTargetCidrNetworkDestinationDto([range], [Port + 1])));
        Assert.True(Allows(address, Cidr("203.0.113.0/24", range)));
    }

    [Theory]
    [InlineData("0.0.0.0", "0.0.0.0/8")]
    [InlineData("0.0.0.1", "0.0.0.0/8")]
    [InlineData("127.0.0.1", "127.0.0.0/8")]
    [InlineData("127.9.9.9", "127.0.0.0/8")]
    [InlineData("169.254.169.254", "169.254.0.0/16")]
    [InlineData("224.0.0.1", "224.0.0.0/4")]
    [InlineData("255.255.255.255", "240.0.0.0/4")]
    [InlineData("::ffff:127.0.0.1", "127.0.0.0/8")]
    [InlineData("::ffff:169.254.169.254", "169.254.0.0/16")]
    [InlineData("::", "::/96")]
    [InlineData("::1", "::/96")]
    [InlineData("::127.0.0.1", "::/96")]
    [InlineData("fe80::1", "fe80::/10")]
    [InlineData("fe80::1%1", "fe80::/10")]
    [InlineData("ff02::1", "ff00::/8")]
    [InlineData("64:ff9b::a9fe:a9fe", "64:ff9b::/96")]
    [InlineData("64:ff9b:1::a9fe:a9fe", "64:ff9b:1::/48")]
    public void Address_of_the_server_itself_or_its_link_is_never_allowed(string address, string range) =>
        Assert.False(Allows(address, Cidr(range)));

    [Fact]
    public void Pod_destination_does_not_open_an_address() => Assert.False(
        Allows(
            "10.0.0.5",
            new DeploymentTargetPodNetworkDestinationDto(
                "storage",
                ImmutableDictionary<string, string>.Empty.Add("app", "s3"),
                [Port])));

    [Fact]
    public void Documented_example_opens_its_address_and_port()
    {
        var guide = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "docs", "deployment-targets.md"));
        var section = guide[guide.IndexOf("#### Backup storage", StringComparison.Ordinal)..];
        var start = section.IndexOf("```json", StringComparison.Ordinal) + "```json".Length;
        var example = section[start..section.IndexOf("```", start, StringComparison.Ordinal)];
        var json = """{"DeploymentTargets":{"Bootstrap":{"WorkloadConfiguration":{""" + example + "}}}}";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var options = new ConfigurationBuilder().AddJsonStream(stream)
            .Build()
            .GetSection(DeploymentTargetOptions.SectionName)
            .Get<DeploymentTargetOptions>()!;
        Assert.True(new DeploymentTargetOptionsValidator().Validate(Options.DefaultName, options).Succeeded);

        var listed = options.Bootstrap
            .WorkloadConfiguration
            .NetworkDestinations
            .ToDomain()
            .ToDto()
            .Get(DeploymentTargetNetworkDestinationsDto.BackupStorageName);

        Assert.True(Allows("192.0.2.20", listed));
        Assert.False(Allows("192.0.2.21", listed));
        Assert.False(DeploymentTargetConnectionRules.Allows(IPAddress.Parse("192.0.2.20"), Port + 1, listed));
    }

    private static bool Allows(string address, DeploymentTargetNetworkDestinationDto? listed) =>
        DeploymentTargetConnectionRules.Allows(IPAddress.Parse(address), Port, listed);

    private static DeploymentTargetCidrNetworkDestinationDto Cidr(params string[] ranges) => new([.. ranges], [Port]);

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Pole.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("The repository root was not found.");
    }
}
