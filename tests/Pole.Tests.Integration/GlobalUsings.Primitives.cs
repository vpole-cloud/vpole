// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

global using Pole.Features.Quotas.Primitives;
global using Pole.Features.StorageProfiles.Primitives;
global using Pole.Features.Outbox.Domain;
global using Pole.Features.Outbox.Contracts;
global using Pole.Workloads;
// Only the probe: the namespace also has a fixture whose name exists here too.
global using SecretLeakProbe = Pole.Testing.SecretLeakProbe;
