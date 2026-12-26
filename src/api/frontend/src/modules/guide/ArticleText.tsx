// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Fragment } from 'react'
import { guideViewId, type Block, type Inline } from '../../shell/articles'
import { useAppServices } from '../../shell/AppContext'

export function InlineText({ content }: { content: readonly Inline[] }) {
  return content.map((part, index) => (
    <Fragment key={index}>{typeof part === 'string' ? part : <MarkedText part={part} />}</Fragment>
  ))
}

function MarkedText({ part }: { part: Exclude<Inline, string> }) {
  const { navigation } = useAppServices()
  switch (part.kind) {
    case 'code':
      return <code>{part.text}</code>
    case 'strong':
      return (
        <strong>
          <InlineText content={part.content} />
        </strong>
      )
    case 'emphasis':
      return (
        <em>
          <InlineText content={part.content} />
        </em>
      )
    case 'article':
      return (
        <a
          href={`${navigation.href(guideViewId, part.id)}${part.section ? `#${part.section}` : ''}`}
        >
          <InlineText content={part.content} />
        </a>
      )
    case 'section':
      return (
        <a href={`#${part.section}`}>
          <InlineText content={part.content} />
        </a>
      )
    case 'external':
      return (
        <a href={part.href} target="_blank" rel="noopener noreferrer">
          <InlineText content={part.content} />
        </a>
      )
  }
}

export function ArticleBlocks({ blocks }: { blocks: readonly Block[] }) {
  return blocks.map((block, index) => <ArticleBlock key={index} block={block} />)
}

function ArticleBlock({ block }: { block: Block }) {
  switch (block.kind) {
    case 'paragraph':
      return (
        <p>
          <InlineText content={block.content} />
        </p>
      )
    case 'heading': {
      const Heading = `h${block.level}` as const
      return (
        // A link to the section moves the focus here.
        <Heading id={block.section} tabIndex={-1}>
          {block.text}
        </Heading>
      )
    }
    case 'list': {
      const List = block.ordered ? 'ol' : 'ul'
      return (
        <List>
          {block.items.map((item, index) => (
            <li key={index}>
              <InlineText content={item} />
            </li>
          ))}
        </List>
      )
    }
    case 'code':
      return (
        <pre tabIndex={0}>
          <code>{block.text}</code>
        </pre>
      )
    case 'table':
      return (
        <div className="ui-table-scroll">
          <table className="ui-table">
            <thead>
              <tr>
                {block.head.map((cell, index) => (
                  <th key={index}>
                    <InlineText content={cell} />
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {block.rows.map((row, index) => (
                <tr key={index}>
                  {row.map((cell, column) => (
                    <td key={column}>
                      <InlineText content={cell} />
                    </td>
                  ))}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )
    case 'separator':
      return <hr />
  }
}
