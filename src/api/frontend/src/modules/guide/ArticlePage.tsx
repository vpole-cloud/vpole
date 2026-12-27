// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { use } from 'react'
import { guideViewId, type ArticleText, type GuideArticle } from '../../shell/articles'
import { useAppServices } from '../../shell/AppContext'
import type { AppServices } from '../../shell/contracts'
import { viewAvailable } from '../../shell/viewAccess'
import { PageHeader } from '../../ui/ResourcePage'
import { ArticleBlocks, InlineText } from './ArticleText'
import './guide.css'
import { useArticlePosition } from './useArticlePosition'

/** One download for each article, so an article that was open shows again without waiting. */
const texts = new Map<GuideArticle, Promise<{ default: ArticleText }>>()
const textOf = (article: GuideArticle) => {
  const text = texts.get(article) ?? article.load()
  texts.set(article, text)
  return text
}

export function ArticlePage({ id }: { id: string }) {
  const { articles, navigation } = useAppServices()
  const article = articles.find((item) => item.id === id)
  if (article) return <Article article={article} />
  return (
    <div className="page">
      <PageHeader
        parent={{ label: 'Guide', href: navigation.href(guideViewId) }}
        title="This article was not found"
      />
      <section className="panel not-found">
        <p>The Guide has no article at this address.</p>
        <a href={navigation.href(guideViewId)}>All articles</a>
      </section>
    </div>
  )
}

function Article({ article }: { article: GuideArticle }) {
  const { navigation } = useAppServices()
  const { default: text } = use(textOf(article))
  useArticlePosition()
  const sections = text.blocks.flatMap((block) =>
    block.kind === 'heading' && block.level === 2 ? [block] : [],
  )
  return (
    <div className="page article-page">
      <article className="panel article">
        <PageHeader
          parent={{ label: 'Guide', href: navigation.href(guideViewId) }}
          title={article.title}
        >
          <InlineText content={text.lead} />
        </PageHeader>
        <ArticleBlocks blocks={text.blocks} />
      </article>
      <aside className="article-aside">
        <ArticleScreen viewId={article.viewId} />
        <nav aria-labelledby="article-sections">
          <h2 id="article-sections">On this page</h2>
          {sections.map(({ section, text }) => (
            <a key={section} href={`#${section}`}>
              {text}
            </a>
          ))}
        </nav>
      </aside>
    </div>
  )
}

/** Leads to the screen that the article describes, or says why the reader cannot open it. */
function ArticleScreen({ viewId }: { viewId: string }) {
  const services = useAppServices()
  const view = services.views.find((item) => item.id === viewId)!
  const obstacle = obstacleOf(view, services)
  if (obstacle === 'unknown') return null
  if (obstacle) return <p>{obstacle}</p>
  const Icon = 'icon' in view.navigation ? view.navigation.icon : undefined
  return (
    <a className="button button--primary" href={services.navigation.href(viewId)}>
      {Icon && <Icon />}
      Open {view.label}
    </a>
  )
}

function obstacleOf(view: AppServices['views'][number], { auth, tenant }: AppServices) {
  if (view.access === 'tenant' && !tenant.active)
    // Without the answer it is not known whether there is a tenant.
    return tenant.none ? `Join a tenant to open ${view.label}.` : 'unknown'
  return viewAvailable(view, { auth, tenant })
    ? null
    : `Your access does not include ${view.label}.`
}
