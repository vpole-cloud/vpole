// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import * as React from 'react'

// A failed test can leave fake timers behind.
const { setImmediate } = globalThis
const now = performance.now.bind(performance)

const internals = (React as unknown as Record<string, { actQueue: unknown[] | null } | undefined>)
  .__CLIENT_INTERNALS_DO_NOT_USE_OR_WARN_USERS_THEY_CANNOT_UPGRADE
if (!internals || !('actQueue' in internals))
  throw new Error('src/test/actToEnd.ts: this version of React keeps its act queue somewhere else.')
const isFree = () => internals.actQueue === null

const longestWait = 5000
/** Longer than the wait itself, whatever limits the run sets, so the hook never times out. */
export const actToEndTimeout = 2 * longestWait
let gaveUp = false

/**
 * Waits for the `act` calls of a failed test. Vitest does not stop a test that passed its time limit,
 * and while its `act` call runs, the `act` calls of the next tests render nothing.
 */
export async function actToEnd() {
  const deadline = now() + longestWait
  let free = false
  while (!gaveUp && !(free && isFree())) {
    // Clears what a rejected act call left in the queue, but changes nothing inside a running one.
    try {
      React.act(() => {})
    } catch {
      // A render that the test left threw. The test has failed already, and the file must still clean up.
    }
    free = isFree()
    // The caller of an act call that just ended goes on now, and can start the next one.
    await new Promise((resolve) => setImmediate(resolve))
    if (now() < deadline) continue
    gaveUp = true
    console.error(
      'actToEnd: an act call of this test does not end, so later tests of the file can fail too.',
    )
  }
}
