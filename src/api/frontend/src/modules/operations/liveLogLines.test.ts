// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import {
  asText,
  completed,
  noLines,
  reconnected,
  withOutput,
  type LiveLogLines,
} from './liveLogLines'

const line = (nanoseconds: number, text: string) =>
  `2026-12-26T20:41:07.${String(nanoseconds).padStart(9, '0')}Z ${text}\n`
const texts = ({ lines }: LiveLogLines) =>
  lines.map(({ text, afterGap }) => `${afterGap ? '… ' : ''}${text}`)

it('joins a line that arrives in parts and separates its time', () => {
  const output = line(120, 'GET /cart 200')
  let log = withOutput(noLines, output.slice(0, 20))
  expect(log.lines).toEqual([])
  log = withOutput(log, output.slice(20) + line(130, 'next'))
  expect(texts(log)).toEqual(['GET /cart 200', 'next'])
  expect(log.lines[0].time).toBe('2026-12-26T20:41:07.000000120Z')
  expect(asText(log.lines)).toBe(output + line(130, 'next'))
})

it('keeps a line without a time, and the last one of a complete output', () => {
  const log = withOutput(noLines, 'plain words\r\n2026 is no time\nno end')
  expect(texts(log)).toEqual(['plain words', '2026 is no time'])
  expect(log.lines[0].time).toBeNull()
  expect(texts(completed(log))).toEqual(['plain words', '2026 is no time', 'no end'])
})

it('leaves out the colors of a terminal', () => {
  const escape = String.fromCharCode(27)
  expect(texts(withOutput(noLines, `${escape}[1;32minfo${escape}[0m started\n`))).toEqual([
    'info started',
  ])
})

describe('a new connection', () => {
  const first = withOutput(noLines, line(1, 'one') + line(2, 'two') + line(2, 'two'))

  it('repeats no line, although two lines have the same time and text', () => {
    const log = withOutput(
      reconnected(first),
      line(1, 'one') + line(2, 'two') + line(2, 'two') + line(2, 'two') + line(3, 'three'),
    )
    expect(texts(log)).toEqual(['one', 'two', 'two', 'two', 'three'])
  })

  it('marks the place where lines may be missing', () => {
    const log = withOutput(reconnected(first), line(8, 'eight') + line(9, 'nine'))
    expect(texts(log)).toEqual(['one', 'two', 'two', '… eight', 'nine'])
    expect(asText(log.lines)).toContain('two\n--- Lines may be missing here. ---\n2026')
  })

  it('compares times of different lengths and zones', () => {
    const early = withOutput(noLines, '2026-12-26T20:41:07.12Z early\n')
    const log = withOutput(
      reconnected(early),
      '2026-12-26T22:41:07.12+02:00 early\n2026-12-26T22:41:07.123+02:00 late\n',
    )
    expect(texts(log)).toEqual(['early', 'late'])
  })

  it('takes a line that was cut off from the new connection', () => {
    const cut = withOutput(first, line(3, 'three').slice(0, -3))
    const log = withOutput(reconnected(cut), line(2, 'two') + line(2, 'two') + line(3, 'three'))
    expect(texts(log)).toEqual(['one', 'two', 'two', 'three'])
  })
})

it('keeps the newest lines and says that older ones left', () => {
  const many = Array.from({ length: 2005 }, (_, index) => line(index, `${index}`)).join('')
  const log = withOutput(noLines, many)
  expect(log.lines).toHaveLength(2000)
  expect(log.lines[0].text).toBe('5')
  expect(log.trimmed).toBe(true)
  const large = withOutput(noLines, `${'a'.repeat(400_000)}\n${'b'.repeat(400_000)}\n`)
  expect(large.lines).toHaveLength(1)
})
