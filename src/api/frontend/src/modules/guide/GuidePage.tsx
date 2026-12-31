// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { articleGroups, guideViewId } from '../../shell/articles'
import { useAppServices } from '../../shell/AppContext'
import { useIntroductionStart } from '../../shell/introductionSteps'
import { firstAdministrationView } from '../../shell/viewAccess'
import { OverviewIcon } from '../../ui/icons'
import { PageHeader } from '../../ui/ResourcePage'
import './guide.css'

export function GuidePage() {
  const { articles, auth, navigation, tenant, views } = useAppServices()
  const introduction = useIntroductionStart()
  const administration = auth.isPlatformAdmin ? firstAdministrationView(views) : undefined
  return (
    <div className="page">
      <PageHeader title="Guide" />
      {introduction && (
        <button
          type="button"
          className="guide-start"
          aria-haspopup="dialog"
          onClick={introduction.start}
        >
          <OverviewIcon />
          <span>
            <strong>See how the console works</strong>
            <small>A few short steps, nothing is created</small>
          </span>
        </button>
      )}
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
          {administration ? (
            <>
              You are a platform administrator.{' '}
              <a href={navigation.href(administration.id)}>Open Administration</a>
            </>
          ) : (
            <>
              To run something in vPole or to see how the console works, you need a tenant. Ask an
              owner of a tenant to invite you. <a href="/">Check for a tenant</a>
            </>
          )}
        </p>
      )}
    </div>
  )
}
