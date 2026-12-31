// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using Pole.Testing;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Pole.Tests.Integration.Infrastructure.IntegrationTestFramework", "Pole.Tests.Integration")]

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>The standard framework of xUnit, which also records the tests that run.</summary>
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
        protected override void RunTestCases(
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions) => base.RunTestCases(
            testCases,
            new RunningTestSink(executionMessageSink, new RunningTestFiles()),
            executionOptions);
    }
}
