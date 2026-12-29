// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const minute = 60000
const day = 24 * 60 * minute
/** The longest gap between two dates of a valid schedule: 29 February across a year such as 2100. */
const longestGap = 8 * 366

/** The values of one field, as `UtcCronSchedule` of the server reads them; undefined when it refuses the text. */
function fieldValues(text: string, minimum: number, maximum: number) {
  const values = new Set<number>()
  for (const part of text.split(',')) {
    const match = /^(?:\*|(\d+)(?:-(\d+))?)(?:\/(\d+))?$/.exec(part)
    if (!match) return
    const [, from, to, every] = match
    const start = from === undefined ? minimum : Number(from)
    const end =
      to !== undefined ? Number(to) : from !== undefined && every === undefined ? start : maximum
    const step = every === undefined ? 1 : Number(every)
    if (start < minimum || end > maximum || start > end || step < 1) return
    for (let value = start; value <= end; value += step) values.add(value)
  }
  return values
}

/**
 * The last planned time of a UTC cron schedule at or before `now`, in milliseconds. Undefined for a
 * schedule that the server would refuse, or that names no date.
 */
export function lastPlannedTime(schedule: string, now: number): number | undefined {
  const fields = schedule.trim().split(/\s+/)
  if (fields.length !== 5) return
  const minutes = fieldValues(fields[0], 0, 59)
  const hours = fieldValues(fields[1], 0, 23)
  const dates = fieldValues(fields[2], 1, 31)
  const months = fieldValues(fields[3], 1, 12)
  const weekdays = fieldValues(fields[4], 0, 7)
  if (!minutes || !hours || !dates || !months || !weekdays) return
  // Sunday is both 0 and 7.
  if (weekdays.delete(7)) weekdays.add(0)
  const everyDate = dates.size === 31
  const everyWeekday = weekdays.size === 7
  const times = [...hours]
    .flatMap((hour) => [...minutes].map((value) => (hour * 60 + value) * minute))
    .sort((a, b) => b - a)
  const today = Math.floor(now / day) * day
  for (let start = today; start >= today - longestGap * day; start -= day) {
    const date = new Date(start)
    if (!months.has(date.getUTCMonth() + 1)) continue
    const onDate = dates.has(date.getUTCDate())
    const onWeekday = weekdays.has(date.getUTCDay())
    // As in cron, two restricted day fields mean "either of them".
    if (everyDate || everyWeekday ? !(onDate && onWeekday) : !(onDate || onWeekday)) continue
    const time = times.find((value) => start + value <= now)
    if (time !== undefined) return start + time
  }
}
