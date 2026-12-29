// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { Button, Notice, StatusBadge } from '../../ui/components'
import { SettingsSection } from '../../ui/Settings'
import { telemetrySection } from './pages'
import { telemetryPermissions } from './permissions'
import { SentTo } from './SentTo'
import './telemetry.css'
import { useGroupDefault } from './useChoices'

/** The default destination of a group, a part of its configuration. */
export function GroupTelemetry({ resourceGroupId }: { resourceGroupId: string }) {
  const { navigation, tenant } = useAppServices()
  const { resource, error, refresh } = useGroupDefault(resourceGroupId)
  if (!tenant.can(telemetryPermissions.readChoice, { resourceGroupId })) return null
  const current = resource?.current
  return (
    <div className="panel settings">
      <SettingsSection
        title="Telemetry"
        description="Where services of this group send data unless they have their own choice."
      >
        {error && (
          <Notice tone="error">
            {error}
            {resource && ' The last known state is shown.'}{' '}
            <Button onClick={() => void refresh()}>Try again</Button>
          </Notice>
        )}
        {!resource && !error && <p role="status">Loading telemetry…</p>}
        {resource &&
          (current ? (
            <div className="settings-section__wide telemetry-stack">
              <SentTo
                destination={current.destination}
                delivery={current.delivery}
                signals={current.signals}
              />
              <p className="field__hint">
                This is the state of the destination. It can count signals that no service of this
                group sends.
              </p>
            </div>
          ) : (
            <div className="settings-section__wide telemetry-state">
              <StatusBadge>Not sent</StatusBadge>
              <p>Only services with their own destination send data.</p>
            </div>
          ))}
        {resource && tenant.can(telemetryPermissions.writeChoice, { resourceGroupId }) && (
          <div className="settings-section__wide row-actions">
            <a
              className="button"
              href={navigation.resourceHref({
                resourceTypeId: 'pole/resource-group',
                resourceId: resourceGroupId,
                section: telemetrySection,
              })}
            >
              {current ? 'Change default' : 'Choose a default'}
            </a>
          </div>
        )}
      </SettingsSection>
    </div>
  )
}
