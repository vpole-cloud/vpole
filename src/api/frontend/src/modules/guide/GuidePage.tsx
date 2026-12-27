// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { articleGroups, guideViewId } from '../../shell/articles'
import { useAppServices } from '../../shell/AppContext'
import { firstPlatformView } from '../../shell/viewAccess'
import { PageHeader } from '../../ui/ResourcePage'
import './guide.css'

export function GuidePage() {
  const { articles, auth, navigation, tenant, views } = useAppServices()
  const platformView = firstPlatformView(views, { auth, tenant })
  return (
    <div className="page">
      <PageHeader title="Guide" />
      <div className="guide-groups">
        {articleGroups.map((group) => {
          const items = articles.filter((article) => article.group === group)
          return (
            items.length > 0 && (
              <section key={group} className="panel">
                <h2 className="panel__title">{group}</h2>
                <ul className="guide-list">
                  {items.map(({ id, title, summary }) => (
                    <li key={id}>
                      <a href={navigation.href(guideViewId, id)}>{title}</a>
                      <small>{summary}</small>
                    </li>
                  ))}
                </ul>
              </section>
            )
          )
        })}
      </div>
      {tenant.none && (
        <p className="guide-tenant">
          {platformView ? (
            <>
              You are a platform administrator.{' '}
              <a href={navigation.href(platformView.id)}>Open the platform pages</a>
            </>
          ) : (
            <>
              To run something in vPole, you need a tenant. Ask an owner of a tenant to invite you.{' '}
              <a href="/">Check for a tenant</a>
            </>
          )}
        </p>
      )}
    </div>
  )
}
