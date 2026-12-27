// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

/// <summary>Finds a secret value in the logs, in every stored document and in what callers got back.</summary>
internal sealed class SecretLeakProbe : ILoggerProvider, ILogger
{
    /// <summary>The value to store as a secret in the test.</summary>
    public const string Marker = "value-that-must-stay-private";

    private readonly ConcurrentQueue<string> _lines = new();

    /// <summary>What was logged, for a test that must first prove that a failure reached the log.</summary>
    public IEnumerable<string> Lines => _lines;

    /// <param name="database">The database whose documents are searched.</param>
    /// <param name="results">What callers got back.</param>
    /// <param name="searched">The log and the collections that must have content, so that the search proves something.</param>
    public async Task AssertNoneAsync(
        IMongoDatabase database,
        IEnumerable<object?> results,
        params string[] searched)
    {
        string[] forms = [Marker, Convert.ToBase64String(Encoding.UTF8.GetBytes(Marker))];
        var texts = results.Where(item => item is not null)
            .Select(item => (Source: item!.GetType().Name, Text: item.ToString()!))
            .Concat(_lines.Select(line => (Source: "log", Text: line)))
            .ToList();
        foreach (var collection in await (await database.ListCollectionNamesAsync()).ToListAsync())
        foreach (var document in await database.GetCollection<BsonDocument>(collection)
                     .Find(FilterDefinition<BsonDocument>.Empty)
                     .ToListAsync())
            texts.Add((collection, document.ToJson()));

        foreach (var source in searched)
            Assert.Contains(texts, item => item.Source == source);
        Assert.All(
            texts,
            item => Assert.All(
                forms,
                form => Assert.False(
                    item.Text.Contains(form, StringComparison.OrdinalIgnoreCase),
                    $"{item.Source} contains a secret value.")));
    }

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        _lines.Enqueue($"{state}");
        return null;
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        _lines.Enqueue($"{formatter(state, exception)} {exception}");
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
            foreach (var (name, value) in values)
                _lines.Enqueue($"{name}={value}");
    }

    public void Dispose()
    {
    }
}
