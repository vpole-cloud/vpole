// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const weekdayNames = [
  'Sunday',
  'Monday',
  'Tuesday',
  'Wednesday',
  'Thursday',
  'Friday',
  'Saturday',
  'Sunday',
]

/** The number of a field that names exactly one value, and that a clock or a calendar has. */
const single = (field: string, most: number) =>
  /^\d+$/.test(field) && Number(field) <= most ? Number(field) : undefined
// The step of a field such as "*/15", when the whole divides evenly, so the pauses are equal.
const evenStep = (field: string, whole: number) => {
  const step = Number(/^\*\/(\d+)$/.exec(field)?.[1])
  return step > 1 && whole % step === 0 ? step : undefined
}
const twoDigits = (value: number) => String(value).padStart(2, '0')

/** A common schedule in words, such as "Every day at 03:00". Undefined for the others: a guess could be wrong. */
export function cronText(schedule: string): string | undefined {
  const fields = schedule.trim().split(/\s+/)
  if (fields.length !== 5) return
  const [minutes, hours, dates, months, weekdays] = fields
  if (months !== '*') return
  const at = single(minutes, 59)
  const daily = dates === '*' && weekdays === '*'
  if (daily && hours === '*') {
    if (minutes === '*') return 'Every minute'
    const step = evenStep(minutes, 60)
    if (step) return `Every ${step} minutes`
    if (at !== undefined) return at === 0 ? 'Every hour' : `Every hour, ${at} min after the hour`
    return
  }
  if (at === undefined) return
  const hourStep = evenStep(hours, 24)
  if (daily && hourStep)
    return `Every ${hourStep} hours${at === 0 ? '' : `, ${at} min after the hour`}`
  const hour = single(hours, 23)
  if (hour === undefined) return
  const time = `${twoDigits(hour)}:${twoDigits(at)}`
  if (daily) return `Every day at ${time}`
  if (dates === '*') {
    if (weekdays === '1-5') return `Monday to Friday at ${time}`
    const weekday = single(weekdays, 7)
    return weekday !== undefined ? `Every ${weekdayNames[weekday]} at ${time}` : undefined
  }
  const date = single(dates, 31)
  return weekdays === '*' && date !== undefined
    ? `Every month on day ${date} at ${time}`
    : undefined
}

/** The schedule in words with its zone, or only the zone when there are no words. */
export function scheduleText(cron: string, timeZone: string) {
  const words = cronText(cron)
  if (!words) return `The schedule is in ${timeZone}.`
  return words.includes(':') ? `${words} ${timeZone}.` : `${words}, in ${timeZone}.`
}
