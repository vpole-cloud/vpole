// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Pole.Features.Shared.Models;
using Pole.Features.WebServices.Application.Auditing;
using Pole.Features.WebServices.Application.Common;
using Pole.Features.WebServices.Application.Declarations;
using Pole.Features.WebServices.Domain;
using Xunit;

namespace Pole.Features.WebServices.Tests;

/// <summary>
///     Several places list the settings of a web service by hand, and a forgotten one is silent: a change of it would
///     start no release, or nobody would see it. These tests change every stored value on its own, so a new setting
///     fails here until each place knows it.
/// </summary>
public sealed class WebServiceSettingCoverageTests
{
    /// <summary>The registry credential is settled by the command, so Git does not compare it.</summary>
    private const string RegistryCredential = "Image.SecretName";

    private static readonly WebServiceSpec Complete = WebServiceTestData.CompleteSpec();

    public static TheoryData<string> Settings => [.. Values(Complete.ToBsonDocument()).Select(item => item.Path)];

    [Fact]
    public void The_complete_specification_has_a_value_for_every_setting() => Assert.Empty(
        Values(Complete.ToBsonDocument())
            .Where(item => item.Value.IsBsonNull || item.Value is BsonArray or BsonDocument)
            .Select(item => item.Path)
            .Concat(Unset(Complete, "", []))
            .Select(path => $"Give {path} a value in {nameof(WebServiceTestData.CompleteSpec)}."));

    [Theory]
    [MemberData(nameof(Settings))]
    public void A_change_of_one_setting_is_another_configuration(string path)
    {
        var changed = Change(path);

        Assert.False(Complete.HasSameConfiguration(changed));
        Assert.False(changed.HasSameConfiguration(Complete));
    }

    [Theory]
    [MemberData(nameof(Settings))]
    public void A_change_of_one_setting_is_audited(string path)
    {
        var service = Service(Complete);

        Assert.Single(WebServiceAudit.ConfigurationChanges(service, service with { Spec = Change(path) }));
    }

    [Theory]
    [MemberData(nameof(Settings))]
    public void An_event_carries_every_setting(string path)
    {
        var changed = Change(path);

        Assert.Equal(changed.ToBsonDocument(), changed.ToSnapshot().ToDomain().ToBsonDocument());
    }

    [Theory]
    [MemberData(nameof(Settings))]
    public void Git_compares_every_setting(string path)
    {
        var changed = Change(path);

        Assert.Equal(path != RegistryCredential, Projection(Complete) != Projection(changed));
        Assert.Equal(path != RegistryCredential, LifecycleHash(Complete) != LifecycleHash(changed));
    }

    private static string Projection(WebServiceSpec spec) => JsonSerializer.Serialize(
        WebServicePlanning.Project(
            spec,
            tags: [],
            "Private",
            new WebServicePlanning.PlanningPlacement("group", "scope", "target"),
            new WebServicePlanning.PlanningCompute("profile", Replicas: 1, JsonElement.Parse("{}")),
            ingress: null));

    private static string LifecycleHash(WebServiceSpec spec) =>
        WebServicePlanning.LifecycleConfigurationHash(Service(spec), placements: []);

    private static WebService Service(WebServiceSpec spec) => WebServiceFactory.Create(
        "web-api",
        WebServiceTestData.TenantId,
        "507f1f77bcf86cd799439003",
        "507f1f77bcf86cd799439004",
        spec,
        WebServiceExposure.Create(),
        WebServiceFactory.DefaultOptions with { Id = "507f1f77bcf86cd799439005" });

    private static WebServiceSpec Change(string path)
    {
        var document = Complete.ToBsonDocument();
        var parts = path.Split('.');
        var parent = parts[..^1]
            .Aggregate(
                (BsonValue)document,
                (value, part) => value is BsonArray array
                    ? array[int.Parse(part, CultureInfo.InvariantCulture)]
                    : value[part]);
        if (parent is BsonArray list)
            list[int.Parse(parts[^1], CultureInfo.InvariantCulture)] = Other(list[^1]);
        else
            parent[parts[^1]] = Other(parent[parts[^1]]);
        return BsonSerializer.Deserialize<WebServiceSpec>(document);
    }

    private static BsonValue Other(BsonValue value) => value switch
    {
        BsonString text => text.Value + "-changed",
        BsonBoolean flag => !flag.Value,
        BsonInt32 number => number.Value + 1,
        BsonInt64 number => number.Value + 1,
        _ => throw new NotSupportedException($"Say how to change a value of the type {value.BsonType}."),
    };

    /// <summary>Every value with its path. An empty list or map is a value itself, because nothing below it would count.</summary>
    private static IEnumerable<(string Path, BsonValue Value)> Values(BsonValue value, string path = "") => value switch
    {
        BsonDocument { ElementCount: > 0 } document => document
            // The name of a subtype comes with its values.
            .Where(element => element.Name != "_t")
            .SelectMany(element => Values(element.Value, Below(path, element.Name))),
        BsonArray { Count: > 0 } array => array.SelectMany((item, index) => Values(
            item,
            Below(path, index.ToString(CultureInfo.InvariantCulture)))),
        _ => [(path, value)],
    };

    /// <summary>
    ///     Stored members without a value. A document can leave them out, so its values do not show them. Only stored
    ///     members count: a computed one can return its own object, as <see cref="WebServiceImage.ResolvedImage" /> does.
    /// </summary>
    private static IEnumerable<string> Unset(
        object? value,
        string path,
        ImmutableHashSet<Type> parents)
    {
        switch (value)
        {
            case null:
                return [path];
            case string:
                return [];
            case IDictionary map:
                return map.Values.Cast<object?>().SelectMany(item => Unset(item, path, parents));
            case IEnumerable list:
                return list.Cast<object?>().SelectMany(item => Unset(item, path, parents));
        }

        var type = value.GetType();
        if (type.IsEnum || type.Namespace?.StartsWith("Pole.", StringComparison.Ordinal) != true)
            return [];
        if (parents.Contains(type))
            throw new NotSupportedException($"{path} is inside another {type.Name}, so this walk could have no end.");

        return BsonClassMap.LookupClassMap(type)
            .AllMemberMaps
            .SelectMany(member => Unset(member.Getter(value), Below(path, member.ElementName), parents.Add(type)));
    }

    private static string Below(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";
}
