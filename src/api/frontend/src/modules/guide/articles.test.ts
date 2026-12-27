// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { appRegistry } from '..'
import type { ArticleText, Block, Inline } from '../../shell/articles'

const files = import.meta.glob<{ default: ArticleText }>('../*/guide/*.md')
const idOf = (path: string) => /([^/]+)\.md$/.exec(path)![1]

const linksIn = (content: readonly Inline[]): Inline[] =>
  content.flatMap((part) =>
    typeof part === 'string' || part.kind === 'code' ? [] : [part, ...linksIn(part.content)],
  )
const textsIn = (block: Block): readonly (readonly Inline[])[] => {
  switch (block.kind) {
    case 'paragraph':
      return [block.content]
    case 'list':
      return block.items
    case 'table':
      return [...block.head, ...block.rows.flat()]
    case 'heading':
    case 'code':
    case 'separator':
      return []
  }
}

/** The links of the articles that lead to no registered article or to none of its sections. */
const brokenLinks = (articles: ReadonlyMap<string, ArticleText>) =>
  [...articles].flatMap(([id, { lead, blocks }]) =>
    [lead, ...blocks.flatMap(textsIn)].flatMap(linksIn).flatMap((link) => {
      if (typeof link === 'string' || (link.kind !== 'article' && link.kind !== 'section'))
        return []
      const target = link.kind === 'article' ? link.id : id
      const found = articles
        .get(target)
        ?.blocks.some((block) => block.kind === 'heading' && block.section === link.section)
      return found || (articles.has(target) && !link.section)
        ? []
        : [`${id}: ${target}#${link.section ?? ''}`]
    }),
  )

it('has one registration for every Markdown file, with the same title', async () => {
  expect(Object.keys(files).map(idOf).sort()).toEqual(
    appRegistry.articles.map(({ id }) => id).sort(),
  )
  for (const path of Object.keys(files)) {
    const article = appRegistry.articles.find(({ id }) => id === idOf(path))!
    const text = (await files[path]()).default
    expect((await article.load()).default).toBe(text)
    expect(text.title).toBe(article.title)
  }
})

it('links only to articles and sections that exist', async () => {
  const articles = new Map<string, ArticleText>()
  for (const { id, load } of appRegistry.articles) articles.set(id, (await load()).default)
  expect(articles.size).toBeGreaterThan(0)
  expect(brokenLinks(articles)).toEqual([])
})

it('finds a broken link in every place of an article', () => {
  const to = (id: string, section?: string): Inline => ({
    kind: 'strong',
    content: [{ kind: 'article', id, section, content: ['text'] }],
  })
  const articles = new Map<string, ArticleText>([
    [
      'one',
      {
        title: 'One',
        lead: [to('missing')],
        blocks: [
          { kind: 'heading', level: 2, section: 'limits', text: 'Limits' },
          { kind: 'paragraph', content: [to('one', 'limits'), to('one'), to('one', 'absent')] },
          { kind: 'list', ordered: false, items: [[to('listed')]] },
          { kind: 'table', head: [[to('head')]], rows: [[[to('cell')]]] },
          { kind: 'paragraph', content: [{ kind: 'section', section: 'own', content: ['text'] }] },
        ],
      },
    ],
  ])
  expect(brokenLinks(articles)).toEqual([
    'one: missing#',
    'one: one#absent',
    'one: listed#',
    'one: head#',
    'one: cell#',
    'one: one#own',
  ])
})
