// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** Moves the focus to the first field with a message, after the render that shows the messages. */
export const focusProblem = (form: HTMLFormElement | null) =>
  requestAnimationFrame(() =>
    form
      ?.querySelector<HTMLElement>(
        '.setting-conflict button, [aria-invalid="true"], .has-error :is(input, select)',
      )
      ?.focus(),
  )
