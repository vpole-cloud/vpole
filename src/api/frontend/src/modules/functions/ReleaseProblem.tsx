// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Notice } from '../../ui/components'
import { failedRelease, failureText } from './model'
import type { FunctionRelease } from './types'

/** Says that the newest release failed. After a failed update the status of the function is "Ready" again. */
export function ReleaseProblem({
  releases,
  live,
  settingsHref,
}: {
  releases: readonly FunctionRelease[] | null
  /** The number of the live release. */
  live?: number
  /** Where the reader can change the settings for the next release. */
  settingsHref?: string
}) {
  const failed = failedRelease(releases)
  if (!failed) return null
  return (
    <Notice tone="error" announce={false}>
      Release {failed.number} did not start.{' '}
      {live ? `Release ${live} stays live.` : 'No release is live.'} {failureText(failed.failure)}
      <FailureMessage>{failed.failure.message}</FailureMessage>
      {settingsHref && (
        <p className="function-restore">
          <a href={settingsHref}>Change the settings</a> to start another release.
        </p>
      )}
    </Notice>
  )
}

/** The message of the server. The code of the tenant can write into it, so it is only text, however long. */
export const FailureMessage = ({ children }: { children: string }) =>
  children && <p className="function-message">{children}</p>
