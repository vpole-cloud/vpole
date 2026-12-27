// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

export interface LogLine {
  id: number
  /** The time as the server sent it; null when the line has none. */
  time: string | null
  /** The time as text that sorts, down to the nanosecond. */
  order: string | null
  text: string
  /** Lines before this one may be missing: the connection was closed for longer than the server looks back. */
  afterGap: boolean
}

export interface LiveLogLines {
  lines: readonly LogLine[]
  /** The start of a line whose end did not arrive yet. */
  pending: string
  /** Set after a new connection, until its first new line: what the reader has already. */
  resume: { order: string; seen: readonly string[]; overlaps: boolean } | null
  nextId: number
  /** Older lines left the view to keep it small. */
  trimmed: boolean
}

export const noLines: LiveLogLines = {
  lines: [],
  pending: '',
  resume: null,
  nextId: 1,
  trimmed: false,
}

const maximumLines = 2000
const maximumCharacters = 512 * 1024
const stamp = /^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,9}))?(Z|[+-]\d\d:\d\d)(?: |$)/
// The colors of a terminal, which a page would show as noise.
const terminalCodes = new RegExp(`${String.fromCharCode(27)}\\[[0-9;?]*[A-Za-z]`, 'g')

function parse(line: string) {
  const match = stamp.exec(line)
  const seconds = match ? Date.parse(`${match[1]}${match[3]}`) / 1000 : NaN
  const known = match && Number.isFinite(seconds)
  return {
    time: known ? match[0].trimEnd() : null,
    order: known ? `${String(seconds).padStart(12, '0')}.${(match[2] ?? '').padEnd(9, '0')}` : null,
    text: (known ? line.slice(match[0].length) : line)
      .replace(/\r$/, '')
      .replace(terminalCodes, ''),
  }
}

/** A new connection sends the last lines again, so those that the reader has must not appear twice. */
export function reconnected(log: LiveLogLines): LiveLogLines {
  const order = log.lines.filter((line) => line.order).at(-1)?.order
  return {
    ...log,
    // The new connection sends a line that was cut off once more, as a whole.
    pending: '',
    resume: order
      ? {
          order,
          seen: log.lines.filter((line) => line.order === order).map(({ text }) => text),
          overlaps: false,
        }
      : null,
  }
}

function added(log: LiveLogLines, complete: readonly string[]): LiveLogLines {
  if (!complete.length) return log
  let { resume, nextId, trimmed } = log
  const lines = [...log.lines]
  for (const item of complete) {
    const line = parse(item)
    let afterGap = false
    if (resume) {
      if (line.order && line.order < resume.order) {
        resume = { ...resume, overlaps: true }
        continue
      }
      if (line.order === resume.order) {
        const index = resume.seen.indexOf(line.text)
        resume = { ...resume, overlaps: true, seen: resume.seen.filter((_, at) => at !== index) }
        if (index >= 0) continue
      } else {
        // The last known line is in what the server sent, or something is missing after it.
        afterGap = !resume.overlaps
        resume = null
      }
    }
    lines.push({ ...line, id: nextId++, afterGap })
  }
  let size = lines.reduce((total, { text }) => total + text.length, 0)
  let first = 0
  while (
    first < lines.length - 1 &&
    (lines.length - first > maximumLines || size > maximumCharacters)
  )
    size -= lines[first++].text.length
  if (first) trimmed = true
  return { ...log, resume, nextId, trimmed, lines: first ? lines.slice(first) : lines }
}

/** Adds output, which can start and end in the middle of a line. */
export function withOutput(log: LiveLogLines, output: string): LiveLogLines {
  const parts = (log.pending + output).split('\n')
  const pending = parts.pop()!
  return { ...added(log, parts), pending }
}

/** The output is complete, so its last line needs no line end. */
export const completed = (log: LiveLogLines): LiveLogLines =>
  log.pending ? { ...added(log, [log.pending]), pending: '' } : log

/** The lines as a file, which says where the page says it that lines may be missing. */
export const asText = (lines: readonly LogLine[]) =>
  lines
    .map(
      ({ time, text, afterGap }) =>
        `${afterGap ? '--- Lines may be missing here. ---\n' : ''}${time ? `${time} ` : ''}${text}\n`,
    )
    .join('')
