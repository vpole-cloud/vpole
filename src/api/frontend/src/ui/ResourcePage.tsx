// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, type ReactNode } from 'react'
import { useAppServices } from '../shell/AppContext'
import { inAnyGroup, type Permission } from '../shell/permissions'
import { EmptyState } from './components'
import { useRevealedItem } from './useRevealedItem'

/** The heading of a page. `parent` links the list that the page belongs to. */
export function PageHeader({
  parent,
  title,
  status,
  children,
  actions,
}: {
  parent?: { label: string; href: string }
  title: string
  status?: ReactNode
  /** One line about the page. */
  children?: ReactNode
  actions?: ReactNode
}) {
  return (
    <header className="page-header">
      {parent && (
        <nav aria-label="Breadcrumb">
          <a href={parent.href}>{parent.label}</a>
          <span aria-hidden="true"> / </span>
          <span aria-current="page">{title}</span>
        </nav>
      )}
      <div className="page-header__main">
        <div>
          <div className="page-header__title">
            <h1>{title}</h1>
            {status}
          </div>
          {children && <p>{children}</p>}
        </div>
        {actions && <div className="row-actions">{actions}</div>}
      </div>
    </header>
  )
}

/** The creation page of a resource that belongs to a resource group. */
export function CreatePage({
  parent,
  title,
  description,
  permission,
  children,
}: {
  parent: { label: string; href: string }
  title: string
  description?: ReactNode
  permission: Permission
  children: ReactNode
}) {
  const { tenant } = useAppServices()
  return (
    <div className="page">
      <PageHeader parent={parent} title={title}>
        {description}
      </PageHeader>
      {tenant.can(permission, inAnyGroup) ? (
        children
      ) : tenant.accessUnknown ? (
        <EmptyState title="Checking your access…" />
      ) : (
        <EmptyState title="Your tenant access cannot create this resource." />
      )}
    </div>
  )
}

/**
 * A page of one resource: its heading, its deployment status and links to its sections. The current
 * section is the content; the module decides which sections stay mounted to keep a draft.
 */
export function ResourcePage({
  id,
  parent,
  title,
  description,
  status,
  actions,
  notices,
  sections,
  section: current,
  children,
}: {
  id: string
  parent: { label: string; href: string }
  title: string
  description?: ReactNode
  /** The one deployment status of the resource, beside its name in every section. */
  status: ReactNode
  actions?: ReactNode
  /** Messages about the whole resource, above every section. */
  notices?: ReactNode
  /** The sections this user can open, in the order of the registration. */
  sections: readonly { id: string; label: string; dirty?: boolean }[]
  section: string
  children: ReactNode
}) {
  const { navigation } = useAppServices()
  const links = useRevealedItem<HTMLElement>(
    '[aria-current]',
    [current, ...sections.map(({ id, dirty }) => `${id}:${Boolean(dirty)}`)].join('|'),
  )
  return (
    <div className="page">
      <PageHeader parent={parent} title={title} status={status} actions={actions}>
        {description}
      </PageHeader>
      {notices}
      <nav
        ref={links}
        className="section-links"
        data-testid="section-links"
        aria-label={`${title} sections`}
      >
        {sections.map((section) => (
          <a
            key={section.id}
            href={navigation.href(navigation.viewId, id, section.id)}
            aria-current={section.id === current ? 'page' : undefined}
          >
            {section.label}
            {section.dirty && (
              <>
                <span aria-hidden="true"> ●</span>
                <span className="visually-hidden">, unsaved changes</span>
              </>
            )}
          </a>
        ))}
      </nav>
      {children}
    </div>
  )
}

/**
 * The page of a resource that the selected tenant does not have. The console cannot know whether
 * another tenant has it, and does not ask: the user chooses where to look.
 */
export function ResourceNotFound({
  kind,
  parent,
  deleted = false,
}: {
  /** The resource in a sentence, such as "database". */
  kind: string
  parent: { label: string; href: string }
  /** The resource was open here while it was being deleted. */
  deleted?: boolean
}) {
  const { navigation, tenant } = useAppServices()
  // The reader asked for the tenant and not for this resource, which has gone meanwhile.
  const leadsToList = Boolean(navigation.returned) && !deleted
  useEffect(() => {
    if (leadsToList) navigation.goTo(navigation.viewId, undefined, { replace: true })
  }, [leadsToList, navigation])
  const others = deleted ? [] : tenant.others
  return (
    <div className="page">
      <PageHeader
        parent={parent}
        title={
          deleted
            ? `This ${kind} was deleted`
            : `This ${kind} was not found in ${tenant.active?.name}`
        }
      />
      <section className="panel not-found">
        {!deleted && (
          <p>
            It may have been deleted, your access may not include it, or it may belong to another
            tenant. A link does not name its tenant.
          </p>
        )}
        {others.length > 0 && (
          <>
            <h2 className="panel__title">Look in another tenant</h2>
            <div className="row-actions">
              {others.map((other) => (
                <button
                  key={other.id}
                  type="button"
                  className="button"
                  onClick={() => tenant.openPageIn(other.id)}
                >
                  Open in {other.name}
                </button>
              ))}
            </div>
          </>
        )}
        <a href={parent.href}>
          All {parent.label} in {tenant.active?.name}
        </a>
      </section>
    </div>
  )
}
