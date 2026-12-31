// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** The view that shows the articles. */
export const guideViewId = 'guide'

/** Text with its marks. A string is always shown as it is, so an article cannot carry HTML. */
export type Inline =
  | string
  | { kind: 'strong' | 'emphasis'; content: readonly Inline[] }
  | { kind: 'code'; text: string }
  /** To another article, to a section of this one, or to an https address. */
  | { kind: 'article'; id: string; section?: string; content: readonly Inline[] }
  | { kind: 'section'; section: string; content: readonly Inline[] }
  | { kind: 'external'; href: string; content: readonly Inline[] }

export type Block =
  | { kind: 'paragraph'; content: readonly Inline[] }
  /** `section` is the anchor that GitHub gives the same heading. */
  | { kind: 'heading'; level: 2 | 3; section: string; text: string }
  | { kind: 'list'; ordered: boolean; items: readonly (readonly Inline[])[] }
  | { kind: 'code'; text: string }
  | {
      kind: 'table'
      head: readonly (readonly Inline[])[]
      rows: readonly (readonly (readonly Inline[])[])[]
    }
  | { kind: 'separator' }

/** An article as `scripts/articles.ts` reads it from its Markdown file at build time. */
export interface ArticleText {
  /** The first heading of the file. */
  title: string
  /** The paragraph below the title. */
  lead: readonly Inline[]
  blocks: readonly Block[]
}

export const articleGroups = ['Basics', 'Applications', 'Administration'] as const

/** An article of the Guide. Its text is `guide/<id>.md` in the module that contributes it. */
export interface GuideArticle {
  /** The last part of its address, `/guide/<id>`. Other pages link to it, so it does not change. */
  id: string
  /** The same as the first heading of the text. */
  title: string
  /** One line about the article, for the Guide page. */
  summary: string
  group: (typeof articleGroups)[number]
  /** The view that the article describes and links to. */
  viewId: string
  /** What people may search for that neither the title nor the summary says. */
  words?: readonly string[]
  load: () => Promise<{ default: ArticleText }>
}
