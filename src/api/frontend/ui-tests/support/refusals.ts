// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Page } from '@playwright/test'
import { expect } from './fixtures'

/** A refusal of the server with a reason that the page has to show. */
export const refused = (reason: string) => () => ({
  status: 409,
  body: { title: 'Refused', status: 409, detail: reason },
})

/**
 * Nothing behind an open question can be read, so the question itself has to say why the server refused.
 * Leaves the question open for the second time, without the reason.
 */
export async function expectReasonInQuestion(
  page: Page,
  { open, confirm, reason }: { open: () => Promise<void>; confirm: string; reason: string },
) {
  const question = page.getByRole('dialog')
  await open()
  await question.getByRole('button', { name: confirm, exact: true }).click()
  await expect(question.getByRole('alert')).toContainText(reason)
  await expect(page.getByText(reason)).toHaveCount(1)
  // The keyboard stays in the question.
  await expect(question.getByRole('button', { name: 'Cancel' })).toBeFocused()
  await question.getByRole('button', { name: 'Cancel' }).click()
  await expect(question).toHaveCount(0)
  await expect(page.getByText(reason)).toHaveCount(0)
  await open()
  await expect(question).toBeVisible()
  await expect(page.getByText(reason)).toHaveCount(0)
}
