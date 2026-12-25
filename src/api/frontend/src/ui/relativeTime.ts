// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const units: [unit: Intl.RelativeTimeFormatUnit, milliseconds: number][] = [
  ['day', 86400000],
  ['hour', 3600000],
  ['minute', 60000],
]
const format = new Intl.RelativeTimeFormat('en', { numeric: 'always' })

/** "2 hours ago"; a time that is newer than a minute, or a little ahead of this clock, is "just now". */
export function relativeTime(at: number, now: number) {
  const [unit, size] = units.find(([, milliseconds]) => now - at >= milliseconds) ?? []
  return unit && size ? format.format(-Math.floor((now - at) / size), unit) : 'just now'
}
