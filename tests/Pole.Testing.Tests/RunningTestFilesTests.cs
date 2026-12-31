// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Pole.Testing.Tests;

public sealed class RunningTestFilesTests : IDisposable
{
    private readonly string _evidence = Path.Combine(Path.GetTempPath(), $"pole-running-{Guid.NewGuid():N}");
    private readonly List<IMessageSinkMessage> _passed = [];

    private string[] Files => Directory.GetFiles(Path.Combine(_evidence, RunningTestFiles.DirectoryName));

    public void Dispose()
    {
        if (Directory.Exists(_evidence))
            Directory.Delete(_evidence, recursive: true);
    }

    [Fact]
    public void A_test_has_a_file_only_while_it_runs()
    {
        var sink = Sink(_evidence);
        var (hanging, ending) = (Test("private-canary"), Test("other-canary"));

        sink.OnMessage(new TestStarting(hanging));
        sink.OnMessage(new TestStarting(ending));
        Assert.Equal(2, Files.Length);
        sink.OnMessage(new TestFinished(ending, 1, "output-canary"));

        var text = File.ReadAllText(Assert.Single(Files));
        Assert.DoesNotContain("canary", text, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(text);
        Assert.Equal(
            ["class", "method", "startedMs"],
            document.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(GetType().FullName, document.RootElement.GetProperty("class").GetString());
        Assert.Equal(nameof(Theory_with_a_value), document.RootElement.GetProperty("method").GetString());
        var started = DateTimeOffset.FromUnixTimeMilliseconds(document.RootElement.GetProperty("startedMs").GetInt64());
        Assert.InRange(started, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        Assert.Equal(3, _passed.Count);
    }

    [Fact]
    public void Storage_that_fails_does_not_stop_the_messages()
    {
        File.WriteAllText(_evidence, "not a directory");
        try
        {
            var sink = Sink(_evidence);
            var test = Test("value");
            Assert.True(sink.OnMessage(new TestStarting(test)));
            Assert.True(sink.OnMessage(new TestFinished(test, 1, null)));
            Assert.Equal(2, _passed.Count);
        }
        finally
        {
            File.Delete(_evidence);
        }
    }

    [Theory]
    [InlineData("value")]
    public void Theory_with_a_value(string value) => Assert.NotEmpty(value);

    private RunningTestSink Sink(string directory) => new(new RecordingSink(_passed), new RunningTestFiles(directory));

    private static XunitTest Test(string value)
    {
        var assembly = new TestAssembly(Reflector.Wrap(Assembly.GetExecutingAssembly()));
        var type = new TestClass(
            new TestCollection(assembly, null, "collection"),
            Reflector.Wrap(typeof(RunningTestFilesTests)));
        var method = new TestMethod(
            type,
            Reflector.Wrap(typeof(RunningTestFilesTests).GetMethod(nameof(Theory_with_a_value))!));
        var testCase = new XunitTestCase(
            new NullMessageSink(),
            TestMethodDisplay.ClassAndMethod,
            TestMethodDisplayOptions.None,
            method,
            [value]);
        return new XunitTest(testCase, $"{nameof(Theory_with_a_value)}(value: {value})");
    }

    private sealed class RecordingSink(
        List<IMessageSinkMessage> messages
    ) : LongLivedMarshalByRefObject, IMessageSink
    {
        public bool OnMessage(IMessageSinkMessage message)
        {
            messages.Add(message);
            return true;
        }
    }
}
