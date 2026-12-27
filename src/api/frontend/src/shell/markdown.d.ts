// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// The plugin in scripts/articles.ts gives the Markdown files of the Guide this shape.
declare module '*.md' {
  const article: import('./articles').ArticleText
  export default article
}
