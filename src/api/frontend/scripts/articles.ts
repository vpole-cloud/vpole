// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { existsSync } from 'node:fs'
import { posix } from 'node:path'
import { lexer, type Token, type Tokens } from 'marked'
import type { Plugin } from 'vite'
import type { ArticleText, Block, Inline } from '../src/shell/articles.ts'

const articleFile = /\/src\/modules\/[^/]+\/guide\/([^/]+)\.md$/

/**
 * Reads the Markdown of an article. It accepts only what the console shows in the same way as GitHub,
 * and throws for everything else, such as HTML, an image or a link that works in only one of them.
 */
export function readArticle(
  markdown: string,
  file: string,
  exists: (path: string) => boolean = existsSync,
): ArticleText {
  const refuse = (what: string, raw: string): never => {
    throw new Error(`${file}: ${what} in an article: ${raw.trim().slice(0, 80)}`)
  }

  const link = ({ href, title, raw, tokens }: Tokens.Link): Inline => {
    const content = inline(tokens)
    if (title) refuse('a link title is not supported', raw)
    if (/^https:\/\//.test(href)) return { kind: 'external', href, content }
    const [path, section, ...rest] = href.split('#')
    if (rest.length || section === '') refuse('this link is not supported', raw)
    if (!path) return { kind: 'section', section, content }
    // A colon starts another scheme, and a slash an address that GitHub reads differently.
    const target = /^[/\\]|:/.test(path) ? '' : posix.join(posix.dirname(file), path)
    const id = articleFile.exec(target)?.[1]
    if (!id) return refuse('a link leads to another article or to an https address', raw)
    if (!exists(target)) refuse('the linked article does not exist', raw)
    return { kind: 'article', id, ...(section && { section }), content }
  }

  const inline = (tokens: readonly Token[]): Inline[] =>
    tokens.map((token) => {
      switch (token.type) {
        case 'text':
          // The parser leaves character references as they are, and GitHub shows the character.
          if (/&(#\w+|\w+);/.test(token.raw)) refuse('a character reference', token.raw)
          return (token as Tokens.Text).text
        case 'escape':
          return (token as Tokens.Escape).text
        case 'codespan':
          return { kind: 'code', text: (token as Tokens.Codespan).text }
        case 'strong':
          return { kind: 'strong', content: inline((token as Tokens.Strong).tokens) }
        case 'em':
          return { kind: 'emphasis', content: inline((token as Tokens.Em).tokens) }
        case 'link':
          return link(token as Tokens.Link)
        default:
          return refuse(`"${token.type}" is not supported`, token.raw)
      }
    })

  const plain = ({ tokens, raw }: Tokens.Heading) => {
    const [text, ...rest] = inline(tokens)
    return typeof text === 'string' && !rest.length ? text : refuse('a heading is plain text', raw)
  }

  const sections = new Set<string>()
  const heading = (token: Tokens.Heading): Block => {
    const text = plain(token)
    if (token.depth !== 2 && token.depth !== 3) refuse('a heading has level 2 or 3', token.raw)
    const section = sectionOf(text)
    if (sections.has(section)) refuse('two headings have the same anchor', token.raw)
    sections.add(section)
    return { kind: 'heading', level: token.depth as 2 | 3, section, text }
  }

  const listItem = ({ task, tokens, raw }: Tokens.ListItem) => {
    const [text, ...rest] = tokens
    if (task || rest.length || text?.type !== 'text') refuse('a list item is one text', raw)
    return inline((text as Tokens.Text).tokens ?? [])
  }

  const block = (token: Token): Block => {
    switch (token.type) {
      case 'paragraph':
        return { kind: 'paragraph', content: inline((token as Tokens.Paragraph).tokens) }
      case 'heading':
        return heading(token as Tokens.Heading)
      case 'list': {
        const { ordered, start, items } = token as Tokens.List
        if (ordered && start !== 1) refuse('a numbered list starts at 1', token.raw)
        return { kind: 'list', ordered, items: items.map(listItem) }
      }
      case 'code':
        return { kind: 'code', text: (token as Tokens.Code).text }
      case 'table': {
        const { header, rows, align } = token as Tokens.Table
        if (align.some(Boolean)) refuse('a table column has no alignment', token.raw)
        const cells = (row: Tokens.TableCell[]) => row.map((cell) => inline(cell.tokens))
        return { kind: 'table', head: cells(header), rows: rows.map(cells) }
      }
      case 'hr':
        return { kind: 'separator' }
      default:
        return refuse(`"${token.type}" is not supported`, token.raw)
    }
  }

  const [title, lead, ...rest] = lexer(markdown).filter(({ type }) => type !== 'space')
  if (title?.type !== 'heading' || (title as Tokens.Heading).depth !== 1)
    return refuse('the first line is the title', markdown)
  if (lead?.type !== 'paragraph') return refuse('a paragraph follows the title', markdown)
  return {
    title: plain(title as Tokens.Heading),
    lead: inline((lead as Tokens.Paragraph).tokens),
    blocks: rest.map(block),
  }
}

/** The anchor that GitHub gives a heading. */
const sectionOf = (heading: string) =>
  heading
    .trim()
    .toLowerCase()
    .replace(/[^\p{L}\p{M}\p{N}\p{Pc} -]/gu, '')
    .replaceAll(' ', '-')

/** Lets a module import its articles, as data and not as Markdown. The parser stays out of the console. */
export const articles = (): Plugin => ({
  name: 'pole-articles',
  transform: {
    filter: { id: articleFile },
    handler: (markdown, file) => ({
      code: `export default ${JSON.stringify(readArticle(markdown, file))}`,
      map: null,
      moduleType: 'js',
    }),
  },
})
