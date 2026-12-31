// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.GitOps.Contracts;
using Pole.Features.WebServices.Application.Commands;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Domain;
using Xunit;

namespace Pole.Features.WebServices.Tests;

/// <summary>REST and the manifest accept the same command, arguments and user.</summary>
public sealed class WebServiceProcessValidationTests
{
    private static readonly ImmutableList<string> TooMany = [.. Enumerable.Repeat("a", 65)];

    public static TheoryData<string, Process> Refused =>
        new()
        {
            { "command", new Process(Command: []) },
            { "command", new Process(Command: ["", "worker.js"]) },
            { "command", new Process(Command: ["node", null!]) },
            { "command", new Process(Command: ["node", "a\0b"]) },
            { "command", new Process(Command: ["node", new string('a', 1025)]) },
            { "command", new Process(Command: TooMany) },
            { "args", new Process(Args: []) },
            { "args", new Process(Args: [null!]) },
            { "args", new Process(Args: ["a\0b"]) },
            { "args", new Process(Args: [new string('a', 1025)]) },
            { "args", new Process(Args: TooMany) },
            { "userId", new Process(UserId: 0) },
            { "userId", new Process(UserId: -1) },
        };

    public static TheoryData<Process> Accepted =>
    [
        new Process(),
        new Process(["node"], ["worker.js", "", "first\nsecond"], 1),
        new Process(Args: ["", "--queue"]),
        new Process([.. TooMany.Skip(1)], [new string('a', 1024)], int.MaxValue),
    ];

    [Theory]
    [MemberData(nameof(Refused))]
    public void Wrong_values_are_refused_with_the_name_of_the_field(string field, Process process)
    {
        Assert.Equal([field], Errors(process).Select(JsonNamingPolicy.CamelCase.ConvertName));
        Assert.Equal("spec." + field, Assert.Throws<DeclarationSchemaException>(() => Declare(process)).Field);
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public void Valid_values_are_accepted_and_kept(Process process)
    {
        Assert.Empty(Errors(process));
        var declared = DeclarationJson.Read<WebServiceDeclaration>(Declare(process));

        Assert.Equal(process.Command, declared.Command);
        Assert.Equal(process.Args, declared.Args);
        Assert.Equal(process.UserId, declared.UserId);
    }

    /// <summary>Kubernetes has no user above the largest int, so the reader of the request refuses it.</summary>
    [Fact]
    public void User_above_the_limit_of_Kubernetes_cannot_be_read()
    {
        var spec = Declare(new Process(UserId: 1000))
            .GetRawText()
            .Replace("1000", "2147483648", StringComparison.Ordinal);

        Assert.ThrowsAny<JsonException>(() => WebServiceDeclarations.NormalizeAndValidate(JsonElement.Parse(spec)));
    }

    [Fact]
    public void Service_that_was_stored_before_these_settings_keeps_the_values_of_its_image()
    {
        var stored = WebServiceTestData.CreateSpec().ToBsonDocument();
        stored.Remove("Command");
        stored.Remove("Args");
        stored.Remove("UserId");

        var read = BsonSerializer.Deserialize<WebServiceSpec>(stored);

        Assert.True(read.HasSameConfiguration(WebServiceTestData.CreateSpec()));
        Assert.Equal((null, null, null), (read.Command, read.Args, read.UserId));
    }

    private static IEnumerable<string> Errors(Process process) => new WebServiceCommandSpecValidator().Validate(
            WebServiceTestData.CommandSpec() with
            {
                Command = process.Command,
                Args = process.Args,
                UserId = process.UserId,
            })
        .Errors
        .Select(error => error.PropertyName);

    private static JsonElement Declare(Process process) => WebServiceDeclarations.NormalizeAndValidate(
        DeclarationJson.Write(
            new WebServiceDeclaration
            {
                ResourceGroup = "group",
                Image = new DeclaredContainerImage("docker.io", "example/worker", "1.0"),
                Placement = new WebServiceDeclarationPlacement("small"),
                Ports = ImmutableList<PortMappingDto>.Empty,
                Probes = new ProbeSpecDto(),
                Command = process.Command,
                Args = process.Args,
                UserId = process.UserId,
            }));

    public sealed record Process(
        ImmutableList<string>? Command = null,
        ImmutableList<string>? Args = null,
        int? UserId = null
    );
}
