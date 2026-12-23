// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentValidation;
using FluentValidation.Internal;
using Microsoft.Extensions.DependencyInjection;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.Http;

[Collection(IntegrationTestCollection.Tenant1)]
public sealed class PagedRequestValidationTests(
    MongoReplicaSetFixture fixture
) : ApiIntegrationTestBase(fixture)
{
    [Theory]
    [InlineData("function-apps")]
    [InlineData("postgres")]
    [InlineData("redis-services")]
    [InlineData("resource-groups")]
    [InlineData("web-services")]
    public async Task List_AcceptsOnlyBoundedPages(string route)
    {
        Assert.Equal(HttpStatusCode.OK, await GetAsync(1, 200));
        Assert.Equal(HttpStatusCode.BadRequest, await GetAsync(1, 201));
        Assert.Equal(HttpStatusCode.BadRequest, await GetAsync(1, 0));
        Assert.Equal(HttpStatusCode.BadRequest, await GetAsync(0, 10));
        Assert.Equal(HttpStatusCode.BadRequest, await GetAsync(int.MaxValue, 200));

        async Task<HttpStatusCode> GetAsync(int pageNumber, int pageSize)
        {
            using var response = await Client.GetAsync($"/api/v1/{route}?pageNumber={pageNumber}&pageSize={pageSize}");
            return response.StatusCode;
        }
    }

    /// <summary>Covers every paged request of the product, so a new list cannot be added without a page limit.</summary>
    [Fact]
    public async Task Every_paged_request_limits_its_page()
    {
        var paged = ProductionFeatures.MediatorRequests
            .Where(type => PageProperty(type, "PageSize") is not null)
            .ToArray();
        Assert.NotEmpty(paged);

        await using var scope = ApiServices.CreateAsyncScope();
        var unlimited = paged.SelectMany(type => new[]
            {
                Accepts(scope.ServiceProvider, type, "PageSize", ("PageSize", int.MaxValue)),
                Accepts(scope.ServiceProvider, type, "PageNumber", ("PageNumber", int.MaxValue), ("PageSize", 10)),
            })
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(unlimited.Length == 0, string.Join(Environment.NewLine, unlimited));
    }

    private static string? Accepts(
        IServiceProvider services,
        Type type,
        string validated,
        params (string Name, int Value)[] values)
    {
        if (PageProperty(type, validated) is null)
            return null;

        var request = RuntimeHelpers.GetUninitializedObject(type);
        foreach (var (name, value) in values)
            PageProperty(type, name)!.SetValue(request, value);

        var context = new ValidationContext<object>(
            request,
            new PropertyChain(),
            new MemberNameValidatorSelector([validated]));
        var validator = (IValidator?)services.GetService(typeof(IValidator<>).MakeGenericType(type));
        return validator is null || validator.Validate(context).IsValid ? $"{type.FullName}.{validated}" : null;
    }

    private static PropertyInfo? PageProperty(Type type, string name) =>
        type.GetProperty(name) is { } property &&
        (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) == typeof(int)
            ? property
            : null;
}
