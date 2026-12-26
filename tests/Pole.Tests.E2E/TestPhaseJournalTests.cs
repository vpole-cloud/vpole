// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Net;
using System.Text.Json;
using k8s.Autorest;
using Pole.Testing;
using Pole.Tests.E2E.Infrastructure;
using Xunit;

namespace Pole.Tests.E2E;

public sealed class TestPhaseJournalTests
{
    [Fact]
    public async Task Failed_kubernetes_call_records_only_status_and_preserves_original_exception()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new TestPhaseJournal("kubernetes failure", directory);
            using var activation = journal.Activate();
            using var response = new HttpResponseMessage(HttpStatusCode.Conflict);
            response.Headers.Add("X-Private", "header-canary");
            var failure = new HttpOperationException("message-credential-canary")
            {
                Response = new HttpResponseMessageWrapper(response, "body-secret-canary"),
            };
            var resources = new TestResourceScope("failed Kubernetes call");
            var observed = await Assert.ThrowsAsync<HttpOperationException>(() =>
                resources.RunAsync(() => Task.FromException(failure)));
            Assert.Same(failure, observed);
            var output = File.ReadAllText(journal.Path);
            Assert.DoesNotContain("canary", output);
            var failed = File.ReadAllLines(journal.Path).Select(line => JsonDocument.Parse(line)).ToArray();
            try
            {
                var record = Assert.Single(
                    failed.Where(record => record.RootElement.GetProperty("phase").GetString() == "Failed"));
                Assert.Equal(409, record.RootElement.GetProperty("status").GetInt32());
            }
            finally
            {
                foreach (var record in failed)
                    record.Dispose();
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Records_only_hashed_identifiers_and_typed_phase_metadata()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new TestPhaseJournal("private-scenario-canary", directory);
            Assert.True(
                journal.Record(
                    TestPhase.RequestStarted,
                    "private-resource-canary",
                    "private-uid-canary",
                    "private-container-canary",
                    request: 1,
                    revision: 7,
                    generation: 2));
            Assert.True(journal.Record(TestPhase.ResponseReceived, status: 200, request: 1));
            var output = File.ReadAllText(journal.Path);
            Assert.False(
                output.Contains("private-", StringComparison.Ordinal),
                "Identifiers must never be recorded as plaintext.");
            var records = File.ReadAllLines(journal.Path).Select(line => JsonDocument.Parse(line)).ToArray();
            try
            {
                Assert.Equal(3, records.Length);
                Assert.Equal("Started", records[0].RootElement.GetProperty("phase").GetString());
                Assert.Equal(64, records[1].RootElement.GetProperty("resource").GetString()!.Length);
                Assert.Equal(200, records[2].RootElement.GetProperty("status").GetInt32());
                Assert.True(
                    records[2].RootElement.GetProperty("elapsedMs").GetInt64() >=
                    records[0].RootElement.GetProperty("elapsedMs").GetInt64());
            }
            finally
            {
                foreach (var record in records)
                    record.Dispose();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(
        """{"code":"redis-services.update.concurrent-change","detail":"canary"}""",
        "redis-services.update.concurrent-change")]
    [InlineData("""{"code":"Bearer canary"}""", null)]
    [InlineData("""{"code":"canary"}""", null)]
    [InlineData("""{"code":{"value":"redis-services.update"}}""", null)]
    [InlineData("""{"title":"canary"}""", null)]
    [InlineData("""["canary"]""", null)]
    [InlineData("canary", null)]
    public void Reads_only_a_well_formed_error_code_from_a_problem(string problem, string? expected) =>
        Assert.Equal(expected, PhaseRequestEvidence.ProblemCode(problem));

    [Fact]
    public void Bounds_records_and_does_not_replace_a_scenario_failure_when_storage_disappears()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new TestPhaseJournal("bounded", directory);
            for (var index = 1; index <= 5000; index++)
            {
                Assert.True(journal.Record(TestPhase.StreamReading, request: index));
                if (index % 500 == 0)
                    Assert.InRange(File.ReadLines(journal.Path).Count(), 1, 1024);
            }

            var records = File.ReadAllLines(journal.Path).Select(line => JsonDocument.Parse(line)).ToArray();
            try
            {
                var phases = records.Select(record => record.RootElement.GetProperty("phase").GetString()).ToArray();
                var gap = Array.IndexOf(phases, "Truncated");
                Assert.Single(phases, "Truncated");
                Assert.Equal("Started", phases[0]);

                long Request(int index) => records[index].RootElement.GetProperty("request").GetInt64();
                // The start and the end of the scenario stay readable, and the gap says how much is missing.
                Assert.Equal(
                    Enumerable.Range(1, gap - 1).Select(number => (long)number),
                    Enumerable.Range(1, gap - 1).Select(Request));
                Assert.Equal(5000, Request(records.Length - 1));
                Assert.InRange(records.Length - gap - 1, 256, 1024);
                Assert.Equal(5001 - (records.Length - 1), records[gap].RootElement.GetProperty("omitted").GetInt64());
                Assert.Equal(
                    Request(gap + 1) - Request(gap - 1) - 1,
                    records[gap].RootElement.GetProperty("omitted").GetInt64());
            }
            finally
            {
                foreach (var record in records)
                    record.Dispose();
            }

            Assert.Equal(new[] { journal.Path }, Directory.GetFiles(directory));
            var unavailable = new TestPhaseJournal("unavailable", directory);
            Directory.Delete(directory, recursive: true);
            Assert.False(unavailable.Record(TestPhase.Failed));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
