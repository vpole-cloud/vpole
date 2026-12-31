// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useRef, useState, type ComponentProps, type ReactNode } from 'react'
import { guideViewId } from '../shell/articles'
import { useAppServices } from '../shell/AppContext'
import { Button, DataTable, Notice } from './components'
import {
  mayCreate,
  seesSomeGroups,
  type ListKind,
  type ListRead,
  type ListState,
} from './listState'

const capitalized = (text: string) => text[0].toUpperCase() + text.slice(1)

type Content<T> =
  | { table: Omit<ComponentProps<typeof DataTable<T>>, 'items'>; children?: undefined }
  /** The rows of a list that is not a table. */
  | { table?: undefined; children: ReactNode }

/**
 * The content of a list in each `state` of `listState`: its rows, or the message that explains why there
 * are none. Only "nothing exists" has a picture and offers the create action.
 */
export function ResourceList<T>({
  kind,
  state,
  read,
  items = [],
  filter,
  noMatch,
  onClearFilters,
  onFirstPage,
  create,
  hint,
  plain = false,
  table,
  children,
}: {
  kind: ListKind
  state: ListState
  read: ListRead
  items?: readonly T[]
  /** The text that the user searched for; a list with other filters leaves it out. */
  filter?: string
  /** One sentence that says what the filters did not find. */
  noMatch?: string
  onClearFilters?: () => void
  onFirstPage?: () => void
  /** Opens the creation page or tab. Without it the message offers no action. */
  create?: { href: string } | { onClick: () => void } | { menu: ReactNode }
  /** What a user who may create has to do first, or where the action is when it is not in this list. */
  hint?: string
  /** Leaves out the picture, for a list that stands beside the main one of its page. */
  plain?: boolean
} & Content<T>) {
  const { navigation, tenant } = useAppServices()
  const container = useRef<HTMLDivElement>(null)
  /** The button that is used here can disappear with its message, so focus stays in the list. */
  const from = (action: () => unknown) => () => {
    container.current?.focus()
    void action()
  }
  // The failure stays in place during the next read, so the button says that it was used.
  const [retrying, setRetrying] = useState(false)
  const retry = (
    <Button
      onClick={from(async () => {
        setRetrying(true)
        await read.refresh()
        setRetrying(false)
      })}
    >
      {retrying ? 'Trying again…' : 'Try again'}
    </Button>
  )
  const content = () => {
    switch (state) {
      case 'rows':
        return (
          <>
            {read.failure && (
              <Notice tone="error">
                {read.failure} The {kind.many} shown may be out of date. {retry}
              </Notice>
            )}
            {table ? <DataTable {...table} items={items} /> : children}
          </>
        )
      case 'loading':
        return (
          <>
            <p className="visually-hidden" role="status">
              Loading {kind.many}…
            </p>
            <Skeleton labels={table?.columns.map((column) => column.label)} />
          </>
        )
      case 'failed':
        return (
          <Message title={`${capitalized(kind.many)} could not be loaded`} role="alert">
            {read.failure && <p>{read.failure}</p>}
            {retry}
          </Message>
        )
      case 'empty-page':
        return (
          <Message title="This page is empty">
            <p>There are fewer {kind.many} now.</p>
            {onFirstPage && <Button onClick={from(onFirstPage)}>Go to the first page</Button>}
          </Message>
        )
      case 'no-match':
        return (
          <Message
            title={
              filter ? `No ${kind.one} matches “${filter}”` : `No ${kind.many} match these filters`
            }
          >
            {noMatch && <p>{noMatch}</p>}
            {onClearFilters && <Button onClick={from(onClearFilters)}>Clear filters</Button>}
          </Message>
        )
      case 'nothing':
        return nothing()
    }
  }
  const nothing = () => {
    const offered = mayCreate(tenant, kind)
    const someGroups = seesSomeGroups(tenant, kind)
    return (
      <Message
        // Until access is known, an empty answer may also come from a narrow access.
        title={
          someGroups
            ? `No ${kind.many} in your groups`
            : tenant.accessUnknown && !kind.installation
              ? `No ${kind.many} to show`
              : `No ${kind.many} yet`
        }
        picture={!plain && <Field free={offered && Boolean(create)} />}
      >
        <p>
          {[
            kind.purpose,
            someGroups && 'You see only the resource groups that your access includes.',
            offered && (hint ?? kind.next),
            kind.create &&
              !offered &&
              !tenant.accessUnknown &&
              `Your access lets you view ${kind.many}, but not ${kind.create.verb ?? 'create'} them.`,
          ]
            .filter(Boolean)
            .join(' ')}
        </p>
        {offered &&
          create &&
          ('menu' in create ? (
            create.menu
          ) : 'href' in create ? (
            <a className="button button--primary" href={create.href}>
              {kind.create!.label}
            </a>
          ) : (
            <Button variant="primary" onClick={create.onClick}>
              {kind.create!.label}
            </Button>
          ))}
        {kind.article && !plain && (
          <a className="list-message__article" href={navigation.href(guideViewId, kind.article.id)}>
            How {kind.many} work
          </a>
        )}
      </Message>
    )
  }
  return (
    <div
      className="resource-list"
      ref={container}
      tabIndex={-1}
      aria-busy={state === 'loading' || undefined}
    >
      {content()}
    </div>
  )
}

function Message({
  title,
  picture,
  role = 'status',
  children,
}: {
  title: string
  picture?: ReactNode
  role?: 'status' | 'alert'
  children?: ReactNode
}) {
  return (
    <div className={`list-message${picture ? ' list-message--picture' : ''}`} role={role}>
      {picture}
      <strong>{title}</strong>
      {children}
    </div>
  )
}

/** The field of the logo; `free` marks the place that the user can fill. */
function Field({ free }: { free: boolean }) {
  return (
    <svg className="list-message__field" viewBox="0 0 300 92" aria-hidden="true">
      <path d="M32.2 8H75.1L69.1 40H22.9ZM80.4 8H123.3L121.1 40H74.9ZM128.6 8H171.4L173.1 40H126.9ZM176.7 8H219.6L225.1 40H178.9ZM224.9 8H267.8L277.1 40H230.9ZM20.5 48H67.6L60.2 88H8.8ZM73.5 48H120.6L117.9 88H66.5ZM179.4 48H226.5L233.5 88H182.1ZM232.4 48H279.5L291.2 88H239.8Z" />
      <path
        className={free ? 'list-message__place' : undefined}
        d="M126.4 48H173.6L175.7 88H124.3Z"
      />
      {free && <path className="list-message__plus" d="M150 58v20M140 68h20" />}
    </svg>
  )
}

/** Three rows without content; the status text beside it says what is loading. */
function Skeleton({ labels = [''] }: { labels?: readonly string[] }) {
  return (
    <div className="ui-table-scroll" aria-hidden="true">
      <table className="ui-table">
        {labels.some(Boolean) && (
          <thead>
            <tr>
              {labels.map((label) => (
                <th key={label}>{label}</th>
              ))}
            </tr>
          </thead>
        )}
        <tbody>
          {[0, 1, 2].map((row) => (
            <tr key={row}>
              {labels.map((label) => (
                <td key={label}>
                  <span className="skeleton" />
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}
