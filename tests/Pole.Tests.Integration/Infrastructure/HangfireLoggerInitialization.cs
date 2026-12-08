// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;
using Hangfire.Mongo.DistributedLock;

namespace Pole.Tests.Integration.Infrastructure;

internal static class HangfireLoggerInitialization
{
    /// <summary>
    /// Hangfire's log provider is process-wide, and every test host that calls <c>AddHangfire</c> replaces it
    /// with one bound to that host's logger factory. <see cref="MongoDistributedLock" /> creates its static
    /// logger on first use; if that happens after such a host was disposed, its type initializer throws and the
    /// type stays unusable for every later test in the process. Initializing it before any host exists keeps
    /// the outcome independent of test order.
    /// </summary>
#pragma warning disable CA2255 // A test assembly owns its process, so its initialization is not a library side effect.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void InitializeBeforeAnyHost() =>
        RuntimeHelpers.RunClassConstructor(typeof(MongoDistributedLock).TypeHandle);
}
