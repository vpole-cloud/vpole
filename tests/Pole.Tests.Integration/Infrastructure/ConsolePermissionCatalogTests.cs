// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.RegularExpressions;
using Pole.Features.Core.Multitenancy;
using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
///     The console mirrors backend permission IDs. Its module <c>permissions.ts</c> files declare each one with a
///     literal, and its test catalog copies the backend catalog; both must agree with the production catalog.
/// </summary>
public sealed partial class ConsolePermissionCatalogTests
{
    private static readonly TenantPermissionCatalog Catalog = new(ProductionFeatures.PermissionSets);

    private static string ConsoleSource => Path.Combine(RepositoryRoot(), "src", "api", "frontend", "src");

    [Fact]
    public void Every_console_permission_exists_in_the_catalog_with_its_scope()
    {
        var errors = new List<string>();
        var declared = 0;
        foreach (var file in ProductionSources())
        {
            var relative = Path.GetRelativePath(ConsoleSource, file).Replace('\\', '/');
            if (relative == "shell/permissions.ts")
                continue;
            var source = File.ReadAllText(file);
            var calls = PermissionCall().Count(source);
            if (calls == 0)
                continue;
            if (!relative.StartsWith("modules/", StringComparison.Ordinal) ||
                Path.GetFileName(file) != "permissions.ts")
            {
                errors.Add($"{relative}: declare permissions only in a module's permissions.ts.");
                continue;
            }

            var literals = LiteralPermission().Matches(source);
            if (literals.Count != calls)
                errors.Add($"{relative}: every permission declaration takes one single-quoted ID literal.");
            foreach (Match literal in literals)
            {
                declared++;
                var id = literal.Groups["id"].Value;
                var scope = literal.Groups["kind"].Value == "tenant"
                    ? TenantPermissionScope.Tenant
                    : TenantPermissionScope.ResourceGroup;
                var permission = Catalog.Permissions.SingleOrDefault(item => item.Id == id);
                if (permission is null)
                    errors.Add($"{relative}: '{id}' is not in the backend permission catalog.");
                else if (permission.Scope != scope)
                    errors.Add($"{relative}: '{id}' is {permission.Scope}-scoped in the backend, not {scope}.");
            }
        }

        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        Assert.True(declared > 0, "No console permission declarations were found.");
    }

    [Fact]
    public void The_console_test_catalog_equals_the_backend_catalog()
    {
        var source = File.ReadAllText(Path.Combine(ConsoleSource, "test", "permissionCatalog.ts"));
        var entries = CatalogEntry().Matches(source);
        // Every entry must have the parsed shape; a malformed one would otherwise drop out silently.
        Assert.Equal(EntryStart().Count(source), entries.Count);
        var mirrored = entries
            .Select(entry => $"{entry.Groups["id"].Value} {entry.Groups["scope"].Value} {entry.Groups["role"].Value}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        var expected = Catalog.Permissions
            .Select(permission => $"{permission.Id} {permission.Scope} {permission.DefaultRole}")
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, mirrored);
    }

    private static IEnumerable<string> ProductionSources() => Directory
        .EnumerateFiles(ConsoleSource, "*.*", SearchOption.AllDirectories)
        .Where(file => file.EndsWith(".ts", StringComparison.Ordinal) ||
            file.EndsWith(".tsx", StringComparison.Ordinal))
        .Where(file => !file.EndsWith(".test.ts", StringComparison.Ordinal) &&
            !file.EndsWith(".test.tsx", StringComparison.Ordinal))
        .Where(file => !Path.GetRelativePath(ConsoleSource, file)
            .Replace('\\', '/')
            .StartsWith("test/", StringComparison.Ordinal));

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pole.slnx")))
                return directory.FullName;
        throw new InvalidOperationException("The repository root containing Pole.slnx was not found.");
    }

    [GeneratedRegex(@"\b(?:tenant|group)Permission\(")]
    private static partial Regex PermissionCall();

    [GeneratedRegex(@"\b(?<kind>tenant|group)Permission\(\s*'(?<id>[^'\\]+)'\s*\)")]
    private static partial Regex LiteralPermission();

    [GeneratedRegex(
        @"\{\s*id:\s*'(?<id>[^']+)',\s*scope:\s*'(?<scope>Tenant|ResourceGroup|AnyMember)',\s*defaultRole:\s*'(?<role>\w+)',?\s*\}")]
    private static partial Regex CatalogEntry();

    [GeneratedRegex(@"\{\s*id:\s*'")]
    private static partial Regex EntryStart();
}
