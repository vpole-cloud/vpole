// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const time = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' })
const dayAndTime = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' })

/** The time on the reader's clock, with the date when it is not today. */
export const clockTime = (at: string, now: number) => {
  const moment = new Date(at)
  return (moment.toDateString() === new Date(now).toDateString() ? time : dayAndTime).format(moment)
}
