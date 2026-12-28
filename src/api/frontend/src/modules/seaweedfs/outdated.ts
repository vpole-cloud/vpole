// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ApiError } from '../../api'

/** The server compares the version that the page showed: 412 for an instance, a code of its own for a bucket. */
export const isOutdated = (error: unknown) =>
  error instanceof ApiError &&
  (error.status === 412 || error.code === 'seaweedfs.revision-conflict')
