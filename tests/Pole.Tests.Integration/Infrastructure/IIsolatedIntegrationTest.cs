// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Xunit;

namespace Pole.Tests.Integration.Infrastructure;

/// <summary>
/// Every test of the class has its own database. The class needs no collection: xUnit then makes it a collection of its
/// own and gives it to the next free thread, so nobody has to balance the classes.
/// </summary>
public interface IIsolatedIntegrationTest : IClassFixture<MongoReplicaSetFixture>;
