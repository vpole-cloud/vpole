// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Notice } from '../../ui/components'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { TenantAccessGate } from '../../ui/TenantAccessGate'
import { ResourceActivity } from '../audit/ResourceActivity'
import { fetchSource } from './api'
import './gitops.css'
import { sourceInterval } from './model'
import { NewPlanPage } from './NewPlanPage'
import { newPlan, sourceList, sourceSections } from './pages'
import { State } from './parts'
import { gitOpsPermissions } from './permissions'
import { PlanPage } from './PlanPage'
import { RunPage } from './RunPage'
import { SourceActions } from './SourceActions'
import { SourceConfiguration } from './SourceConfiguration'
import { SourceNotices } from './SourceNotices'
import { SourcePlans } from './SourcePlans'
import { SourceResourceList } from './SourceResourceList'
import { SourceRunList } from './SourceRunList'
import { SourceState } from './SourceState'
import { directoryName, repositoryName, sourceWords, unknownState } from './texts'
import type { GitOpsSource } from './types'
import { useGitOpsQuery } from './useGitOpsQuery'
import { useSourceCommands } from './useSourceCommands'

interface Place {
  section: string
  /** The run or plan that is open. */
  item?: string
}

export function SourcePage(props: { id: string } & Place) {
  return (
    <TenantAccessGate title={sourceList} permission={gitOpsPermissions.read}>
      <LoadedSource {...props} />
    </TenantAccessGate>
  )
}

function LoadedSource({ id, ...place }: { id: string } & Place) {
  const { navigation } = useAppServices()
  const [deleting, setDeleting] = useState(false)
  const read = useGitOpsQuery(['source', id], true, sourceInterval, (api, signal) =>
    fetchSource(api, id, signal),
  )
  const parent = { label: sourceList, href: navigation.href('gitops') }
  if (read.errorStatus === 404 && !(deleting && read.resource))
    return <ResourceNotFound kind="GitOps source" parent={parent} />
  if (!read.resource)
    return (
      <div className="page">
        <PageHeader parent={parent} title="GitOps source" />
        <EmptyState
          title={read.failure ? 'Unable to open this source.' : 'Loading source…'}
          error={Boolean(read.failure)}
        >
          {read.failure && (
            <>
              <p>{read.failure}</p>
              <Button onClick={() => void read.refresh()}>Try again</Button>
            </>
          )}
        </EmptyState>
      </div>
    )
  return (
    <Source
      key={`${read.origin.identity}:${id}`}
      {...place}
      source={read.resource}
      failure={read.failure}
      healthy={hasHealthyCurrentQueryData(read) && !read.failure}
      onRefresh={() => void read.refresh()}
      onDeleting={setDeleting}
    />
  )
}

function Source({
  source,
  section,
  item,
  failure,
  healthy,
  onRefresh,
  onDeleting,
}: Place & {
  source: GitOpsSource
  /** Why the last read failed. It stays until a read succeeds. */
  failure: string
  healthy: boolean
  onRefresh: () => void
  onDeleting: (running: boolean) => void
}) {
  const { tenant, navigation } = useAppServices()
  const { id, repository } = source
  const canManage = tenant.can(gitOpsPermissions.manage)
  const commands = useSourceCommands({
    source,
    healthy,
    allowed: canManage,
    place: `${section}/${item ?? ''}`,
    onRefresh,
    onDeleting,
    onDeleted: () =>
      navigation.openResource(
        { resourceTypeId: gitOpsSourceResourceType, resourceId: 'catalog' },
        { replace: true },
      ),
  })
  const [settingsVisited, setSettingsVisited] = useState(section === 'settings')
  const [settingsDirty, setSettingsDirty] = useState(false)
  if (section === 'settings' && !settingsVisited) setSettingsVisited(true)
  const planning = section === 'plans' && item === newPlan
  // The task of the form that was opened last, until it ends in a plan or is closed.
  const [form, setForm] = useState<string | null>(planning ? navigation.search : null)
  const [formDirty, setFormDirty] = useState(false)
  if (planning && form !== navigation.search) setForm(navigation.search)
  const onRetry = canManage && healthy ? () => commands.begin('retry') : undefined
  const content = () => {
    switch (section) {
      case 'overview':
        return <SourceState source={source} unknown={Boolean(failure)} onRetry={onRetry} />
      case 'resources':
        return <SourceResourceList source={source} canManage={canManage} />
      case 'runs':
        return item ? (
          <RunPage key={item} source={source} runId={item} onRetry={onRetry} />
        ) : (
          <SourceRunList source={source} />
        )
      case 'plans':
        if (planning) return null
        return item ? (
          <PlanPage
            key={item}
            source={source}
            planId={item}
            canManage={canManage}
            healthy={healthy}
          />
        ) : (
          <SourcePlans
            source={source}
            canManage={canManage}
            draftHref={
              formDirty ? navigation.href('gitops', id, 'plans', newPlan) + form : undefined
            }
          />
        )
      case 'activity':
        return <ResourceActivity live resourceType={gitOpsSourceResourceType} resourceId={id} />
    }
  }
  return (
    <ResourcePage
      id={id}
      parent={{ label: sourceList, href: navigation.href('gitops') }}
      title={repositoryName(repository)}
      description={
        <>
          GitOps source · {repository.branch} · {directoryName(repository)}
        </>
      }
      status={
        // An old answer does not say that the source is still synced.
        <State words={failure ? unknownState : sourceWords(source)} testId="source-status" />
      }
      // A plan has its own main action.
      actions={
        canManage &&
        !failure &&
        !(section === 'plans' && item) && (
          <SourceActions source={source} busy={commands.busy} onCommand={commands.begin} />
        )
      }
      notices={
        <>
          {failure && (
            <Notice tone="error">
              {failure} The last loaded data is shown.{' '}
              <Button onClick={onRefresh}>Try again</Button>
            </Notice>
          )}
          <SourceNotices source={source} item={item} canManage={canManage} />
          {commands.dialog}
        </>
      }
      section={section}
      sections={sourceSections.map((entry) => ({
        ...entry,
        dirty: (entry.id === 'settings' && settingsDirty) || (entry.id === 'plans' && formDirty),
      }))}
    >
      {content()}
      {/* These two stay mounted, so a draft survives a look at another section. */}
      {settingsVisited && (
        <div hidden={section !== 'settings'}>
          <div className="gitops-column">
            <SourceConfiguration
              source={source}
              canManage={canManage}
              healthy={healthy}
              onDirtyChange={setSettingsDirty}
              onRefresh={onRefresh}
            />
          </div>
        </div>
      )}
      {form !== null && (
        <div hidden={!planning}>
          <NewPlanPage
            key={form}
            search={form}
            source={source}
            canManage={canManage}
            healthy={healthy}
            active={planning}
            onDirtyChange={setFormDirty}
            onRefresh={onRefresh}
            onClose={() => setForm(null)}
          />
        </div>
      )}
    </ResourcePage>
  )
}
