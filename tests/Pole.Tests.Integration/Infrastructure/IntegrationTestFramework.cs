// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Pole.Testing;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Pole.Tests.Integration.Infrastructure.IntegrationTestFramework", "Pole.Tests.Integration")]

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
/// The standard framework of xUnit, which also records the tests that run and stops the MongoDB servers at the end.
/// </summary>
public sealed class IntegrationTestFramework(
    IMessageSink messageSink
) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) => new Executor(
        assemblyName,
        SourceInformationProvider,
        DiagnosticMessageSink);

    private sealed class Executor(
        AssemblyName assemblyName,
        ISourceInformationProvider sourceInformationProvider,
        IMessageSink diagnosticMessageSink
    ) : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        // The base method is async void too; xUnit waits for the message that the assembly has finished.
        protected override async void RunTestCases(
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
        {
            using var runner = new Runner(
                TestAssembly,
                testCases,
                DiagnosticMessageSink,
                new RunningTestSink(executionMessageSink, new RunningTestFiles()),
                executionOptions);
            await runner.RunAsync();
        }
    }

    private sealed class Runner(
        ITestAssembly testAssembly,
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink diagnosticMessageSink,
        IMessageSink executionMessageSink,
        ITestFrameworkExecutionOptions executionOptions
    ) : XunitTestAssemblyRunner(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
    {
        protected override async Task BeforeTestAssemblyFinishedAsync()
        {
            await Aggregator.RunAsync(MongoReplicaSetFixture.StopServersAsync);
            await base.BeforeTestAssemblyFinishedAsync();
        }
    }
}
