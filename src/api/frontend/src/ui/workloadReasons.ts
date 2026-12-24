// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const explanations: Record<string, string> = {
  ImageRunsAsRoot:
    'The image runs as root, which is not allowed. Add a numeric non-root USER to its Dockerfile, for example USER 1000',
  ImageUserNotNumeric:
    'The image names its user, so Kubernetes cannot verify that it is not root. Use a numeric USER in its Dockerfile, for example USER 1000',
}

/** Explains the reasons that need a change to the image; other codes are shown as reported. */
export const workloadReason = (code: string) => explanations[code] ?? code
