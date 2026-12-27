// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { readArticle } from './articles.ts'

const file = '/console/src/modules/redis/guide/redis.md'
const known = ['/console/src/modules/web-services/guide/web-services.md']
const read = (body: string, start = '# Redis\n\nA cache.\n\n') =>
  readArticle(start + body, file, (path) => known.includes(path))
const blocksOf = (body: string) => read(body).blocks

describe('an article', () => {
  it('has a title, a lead and blocks', () => {
    expect(read('## When to use it?\n\nFor **short** `keys`, *not* \\*files\\*.')).toEqual({
      title: 'Redis',
      lead: ['A cache.'],
      blocks: [
        { kind: 'heading', level: 2, section: 'when-to-use-it', text: 'When to use it?' },
        {
          kind: 'paragraph',
          content: [
            'For ',
            { kind: 'strong', content: ['short'] },
            ' ',
            { kind: 'code', text: 'keys' },
            ', ',
            { kind: 'emphasis', content: ['not'] },
            ' ',
            '*',
            'files',
            '*',
            '.',
          ],
        },
      ],
    })
  })
  it('has lists, tables, code and a separator', () => {
    expect(blocksOf('- one\n- two\n\n1. first\n\n---\n\n```\na < b\n```')).toEqual([
      { kind: 'list', ordered: false, items: [['one'], ['two']] },
      { kind: 'list', ordered: true, items: [['first']] },
      { kind: 'separator' },
      { kind: 'code', text: 'a < b' },
    ])
    expect(blocksOf('| Role | May |\n| --- | --- |\n| Viewer | read |')).toEqual([
      { kind: 'table', head: [['Role'], ['May']], rows: [[['Viewer'], ['read']]] },
    ])
  })
  it('gives a heading the anchor of GitHub', () => {
    const anchors = blocksOf('## CPU, memory & disk\n\n### vPole’s own_name - 2').map(
      (block) => block.kind === 'heading' && block.section,
    )
    expect(anchors).toEqual(['cpu-memory--disk', 'vpoles-own_name---2'])
  })
})

describe('a link', () => {
  const link = (address: string) => {
    const [block] = blocksOf(`[text](${address})`)
    return block.kind === 'paragraph' && block.content[0]
  }
  const content = ['text']
  it('leads to an article, a section or an https address', () => {
    const article = '../../web-services/guide/web-services.md'
    expect(link(article)).toEqual({ kind: 'article', id: 'web-services', content })
    expect(link(`${article}#limits`)).toEqual({
      kind: 'article',
      id: 'web-services',
      section: 'limits',
      content,
    })
    expect(link('#limits')).toEqual({ kind: 'section', section: 'limits', content })
    expect(link('https://example.com/a#b')).toEqual({
      kind: 'external',
      href: 'https://example.com/a#b',
      content,
    })
  })
  it.each([
    'javascript:alert(1)',
    'JavaScript:alert(1)',
    'data:text/html,x',
    'http://example.com',
    'mailto:ada@example.com',
    '//example.com/src/modules/web-services/guide/web-services.md',
    '/src/modules/web-services/guide/web-services.md',
    '/guide/web-services',
    '../README.md',
    '../../web-services/README.md',
    '#',
  ])('does not lead to %s', (address) => {
    expect(() => blocksOf(`[text](${address})`)).toThrow(file)
  })
  it('does not lead to a missing article', () => {
    expect(() => blocksOf('[text](../../redis/guide/missing.md)')).toThrow('does not exist')
  })
})

it.each([
  ['an HTML block', '<script>alert(1)</script>'],
  ['HTML in a text', 'A <b onclick="alert(1)">word</b>.'],
  ['a comment', '<!-- hidden -->'],
  ['an image', '![picture](https://example.com/a.png)'],
  ['a character reference', 'A &lt; B'],
  ['an address that only the parser links', 'See www.example.com'],
  ['a quote', '> quoted'],
  ['a task', '- [ ] open'],
  ['a nested list', '- one\n  - two'],
  ['a list that starts later', '3. third'],
  ['an aligned column', '| Role |\n| ---: |\n| Viewer |'],
  ['a second title', '# Another'],
  ['a marked heading', '## The `code`'],
  ['two sections with one anchor', '## Limits\n\n## Limits'],
])('refuses %s', (_, body) => {
  expect(() => read(body)).toThrow(file)
})

it.each([
  ['a title', 'Text only.'],
  ['a lead', '# Redis\n\n## Limits'],
])('needs %s', (_, markdown) => {
  expect(() => read('', markdown)).toThrow(file)
})
