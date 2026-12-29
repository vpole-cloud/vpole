// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Pole.ASP.Helpers;
using Pole.Features.Postgres.Application.Endpoints;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Api;

/// <summary>
///     An endpoint that sends a shared command refuses a field that it does not know. An ignored one would look accepted:
///     a misspelled field, or one of an earlier version of the request.
/// </summary>
[Collection(IntegrationTestCollection.Tenant4)]
public sealed class CommandRequestBodyTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    [Fact]
    public void Every_object_in_the_body_of_a_command_refuses_unknown_fields()
    {
        var defaults = RequestBodyTypes.Json(ApiServices).UnmappedMemberHandling;
        var objects = RequestBodyTypes.Find(ApiServices)
            .Where(item => item.Endpoint.Metadata.GetMetadata<SentRequestMetadata>() is not null &&
                item.Type.Kind == JsonTypeInfoKind.Object)
            .ToArray();

        // The search reaches a body, a record in it, and an optional record of C# and of F#.
        var paths = objects.Select(item => item.Path).ToArray();
        Assert.Contains("PUT /api/v1/seaweedfs/{Name} body", paths);
        Assert.Contains("POST /api/v1/resource-connections/ body.source", paths);
        Assert.Contains("POST /api/v1/redis-services/ body.placement", paths);
        Assert.Contains(
            objects,
            item => item.Path == "PUT /api/v1/postgres/{Name} body.storage" &&
                item.Type.Type == typeof(UpdatePostgresClusterStorage));
        var open = objects
            .Where(item => (item.Type.UnmappedMemberHandling ?? defaults) != JsonUnmappedMemberHandling.Disallow)
            .Select(item => $"{item.Path}: {item.Type.Type.FullName}")
            .ToArray();
        Assert.True(
            open.Length == 0,
            "These types ignore an unknown field. Declare [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling." +
            $"Disallow)] on them:{Environment.NewLine}{string.Join(Environment.NewLine, open)}");
    }
}
