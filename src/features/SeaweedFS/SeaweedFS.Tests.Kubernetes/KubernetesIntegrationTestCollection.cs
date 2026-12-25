// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Pole.Testing;
using Xunit;

namespace Pole.Features.SeaweedFS.Tests.Kubernetes;

[CollectionDefinition(KubernetesIntegrationTestBase.CollectionName)]
public sealed class KubernetesIntegrationTestCollection : ICollectionFixture<KubernetesClusterFixture>;
