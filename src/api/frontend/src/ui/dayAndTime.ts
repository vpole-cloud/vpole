// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const startOfDay = (at: Date) => new Date(at.getFullYear(), at.getMonth(), at.getDate()).getTime()

/** A moment inside a sentence, such as "today at 14:02" or "on 12 Nov 2026 at 14:02". */
export function dayAndTime(value: string, now: number): string {
  const at = new Date(value)
  const time = at.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
  // A day of a clock change is an hour longer or shorter.
  const days = Math.round((startOfDay(new Date(now)) - startOfDay(at)) / 86_400_000)
  if (days === 0) return `today at ${time}`
  if (days === 1) return `yesterday at ${time}`
  return `on ${at.toLocaleDateString([], { day: 'numeric', month: 'short', year: 'numeric' })} at ${time}`
}
