// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { workloadReason } from '../../ui/workloadReasons'

const reasons: Record<string, string> = {
  ImageRunsAsRoot:
    'The image runs as root, which is not allowed. Set a User ID above 0 if its files allow that. Otherwise add a numeric non-root USER to the Dockerfile, for example USER 1000',
  ImageUserNotNumeric:
    'The image names its user, so Kubernetes cannot verify that it is not root. Set the User ID of that user, or use a numeric USER in the Dockerfile, for example USER 1000',
}

/** The shared explanations, but on a page of a web service the reader does not need to be told the kind. */
export const instanceReason = (code: string) =>
  Object.hasOwn(reasons, code) ? reasons[code] : workloadReason(code)
