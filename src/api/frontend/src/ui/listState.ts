// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { LoadStatus } from '../api/types'
import type { GuideArticle } from '../shell/articles'
import type { AppServices } from '../shell/contracts'
import type { Permission, PermissionContext } from '../shell/permissions'

/** The words of one list and the permissions that its messages depend on. */
export interface ListKind {
  /** One item and several of them inside a sentence, such as "web service" and "web services". */
  one: string
  many: string
  /** One sentence that says what the resource is for. */
  purpose: string
  /** The article that explains the resource; the message of an empty list links to it. */
  article?: GuideArticle
  /** What to do next, for a user who may create. */
  next?: string
  /**
   * The read permission of a list that shows only the reader's resource groups. Without it in every
   * group an empty answer does not mean that nothing exists.
   */
  read?: Permission
  /** A list of the administration area. The shell checked the role, and no permission of a tenant applies. */
  installation?: boolean
  create?: {
    label: string
    /** The verb of the action in "but not create them". */
    verb?: string
    /** Left out in a list of the installation. */
    permission?: Permission
    context?: PermissionContext
  }
}

/** The part of `useScopedQuery` that decides what a list shows. */
export interface ListRead {
  resource: unknown
  isCurrent: boolean
  /** The rows or their absence were cached before this view opened and are being read again. */
  isUnconfirmed: boolean
  status: LoadStatus
  /** The last failure, also while the next read runs. */
  failure: string
  refresh: () => unknown
}

export type ListState = 'rows' | 'loading' | 'failed' | 'empty-page' | 'no-match' | 'nothing'

/**
 * What a list shows. The order matters: each state is claimed only when the ones before it are ruled
 * out, and "nothing exists" only after an answer for this very page and filter.
 */
export function listState(
  read: Omit<ListRead, 'refresh'>,
  /** The rows to show, which may still belong to the page or filter before this one. */
  count: number,
  {
    filtered = false,
    laterPage = false,
    total = 0,
  }: {
    filtered?: boolean
    laterPage?: boolean
    /** The size of the whole list, when the API counts it. */
    total?: number
  } = {},
): ListState {
  // During the retry of a failed page or filter the rows are those of the one before it.
  if (count > 0 && (read.isCurrent || !read.failure)) return 'rows'
  if (read.status === 'error' || read.failure) return 'failed'
  // Not `status`, which is "loading" during every background read of an answered list.
  if (read.resource === null || !read.isCurrent || read.isUnconfirmed) return 'loading'
  if (laterPage) return 'empty-page'
  // The last row of this page was just removed, and the next read brings the others.
  if (total > 0) return 'loading'
  return filtered ? 'no-match' : 'nothing'
}

/**
 * Whether the search, the pages and the create action of the header have a use. An empty list offers its
 * create action in the message, and before the first answer it is not known which of the two applies.
 */
export function showsListTools(
  state: ListState,
  read: Pick<ListRead, 'resource' | 'isUnconfirmed'>,
  narrowed = false,
) {
  return (
    state !== 'nothing' &&
    (narrowed || state !== 'loading' || (read.resource !== null && !read.isUnconfirmed))
  )
}

/** Whether effective access offers the create action of a list; an unknown answer does not. */
export const mayCreate = (
  { can }: Pick<AppServices['tenant'], 'can'>,
  { create, installation }: ListKind,
) =>
  Boolean(create && (installation || (create.permission && can(create.permission, create.context))))

/** Whether the reader is known to see only some resource groups of the tenant. */
export const seesSomeGroups = (
  { can, accessUnknown }: Pick<AppServices['tenant'], 'can' | 'accessUnknown'>,
  { read }: ListKind,
) => Boolean(read && !accessUnknown && !can(read))
