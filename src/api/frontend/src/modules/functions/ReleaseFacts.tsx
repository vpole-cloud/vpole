// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Facts } from '../../ui/Facts'
import { RelativeTime } from '../../ui/RelativeTime'
import type { FunctionRelease } from './types'

/** What a release runs and with how much. */
export function ReleaseFacts({ release }: { release: FunctionRelease }) {
  const { image, scaling, resources } = release.spec
  const { minInstances: min, maxInstances: max } = scaling
  return (
    <Facts
      facts={[
        [
          'Release',
          <>
            {release.revisionNumber}, created <RelativeTime at={release.createdAtUtc} />
          </>,
        ],
        [
          'Image',
          <code className="function-text">
            {image.server}/{image.name}:{image.tag}
          </code>,
        ],
        [
          'Instances',
          <>
            {min === max ? min : `${min} to ${max}`}
            {min === 0 && (
              <p className="field__hint function-note">
                Scale to zero: without work it stops, and the next call or timer starts it again.
              </p>
            )}
          </>,
        ],
        [
          'Each instance',
          <>
            {resources.requests.cpuMillis} mCPU, {resources.requests.memoryMi} MiB
            <p className="field__hint function-note">
              At most {resources.limits.cpuMillis} mCPU, {resources.limits.memoryMi} MiB
            </p>
          </>,
        ],
      ]}
    />
  )
}
