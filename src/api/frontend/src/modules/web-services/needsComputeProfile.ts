// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AvailableComputeProfile } from '../../types'

/** Without a default profile the API rejects a creation without a profile, so the user must select one. */
export const needsComputeProfile = (profiles: Pick<AvailableComputeProfile, 'isDefault'>[]) =>
  profiles.length > 0 && !profiles.some((profile) => profile.isDefault)
