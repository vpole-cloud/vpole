// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { notifyManager } from '@tanstack/react-query'
import { afterEach } from 'vitest'
import { actToEnd, actToEndTimeout } from './actToEnd'

// React act drains microtasks; keep query delivery deterministic without real sleeps.
notifyManager.setScheduler(queueMicrotask)

// jsdom has no layout, so the shell's scroll to the top of a new page has nothing to do there.
if (typeof window !== 'undefined') window.scrollTo = () => {}

// Runs before an afterEach at the top level of the test file; see sequence.hooks in vite.config.ts.
afterEach(async ({ task }) => {
  if (task.result?.state === 'fail') await actToEnd()
}, actToEndTimeout)
