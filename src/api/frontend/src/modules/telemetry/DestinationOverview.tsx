// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { Button, DataTable, Notice } from '../../ui/components'
import { CopyFact } from '../../ui/CopyButton'
import { relativeTime } from '../../ui/relativeTime'
import { secretType } from '../secrets/pages'
import { systemAuthority } from './ConnectionFields'
import { protocolNames } from './connection'
import { deliveryMeaning, FailureReason, StateBadge } from './DeliveryState'
import { DestinationUsers } from './DestinationUsers'
import { requestedDestination, telemetrySection } from './pages'
import { telemetryPermissions } from './permissions'
import { SecretName } from './SecretName'
import './telemetry.css'
import { helpOf, isOld, signalNames, textsOf } from './texts'
import { clockTime } from './times'
import type { TelemetryDeliveryState, TelemetryDestination, TelemetrySignal } from './types'
import { isUsed } from './usage'
import type { SecretChoices } from './useSecretChoices'

export function DestinationOverview({
  destination,
  groupName,
  secrets,
  editHref,
  restoring,
  onRestore,
}: {
  destination: TelemetryDestination
  groupName: (id: string) => string | undefined
  secrets: SecretChoices
  /** The section with the settings, when the reader may change them. */
  editHref?: string
  restoring: boolean
  /** Saves the same settings again, which gives the destination its secrets back. */
  onRestore: () => void
}) {
  const { navigation, tenant } = useAppServices()
  const { settings, delivery, usedBy } = destination
  const edit = editHref && (
    <a className="button" href={editHref}>
      Edit
    </a>
  )
  const used = isUsed(usedBy)
  return (
    <>
      {delivery && (
        <FailureNotice
          destination={destination}
          delivery={delivery}
          secrets={secrets}
          edit={edit}
          restore={
            editHref && (
              <Button disabled={restoring} onClick={onRestore}>
                {restoring ? 'Restoring…' : 'Restore access'}
              </Button>
            )
          }
        />
      )}
      {used ? (
        <DeliveryBySignal delivery={delivery} sendsHeaders={settings.headers.length > 0} />
      ) : (
        <section className="panel" aria-label="Who should send data here?">
          <h2 className="panel__title">Who should send data here?</h2>
          <p>Nothing is sent yet, so vPole does not know if the destination accepts data.</p>
          <dl className="create-summary">
            <div>
              <dt>All services of a group</dt>
              <dd>
                {tenant.can(telemetryPermissions.writeChoice, {
                  resourceGroupId: destination.resourceGroupId,
                }) ? (
                  <a
                    href={navigation.resourceHref({
                      resourceTypeId: 'pole/resource-group',
                      resourceId: destination.resourceGroupId,
                      section: telemetrySection,
                      query: { [requestedDestination]: destination.id },
                    })}
                  >
                    Make it the default of {groupName(destination.resourceGroupId) ?? 'its group'}
                  </a>
                ) : (
                  'Make it the default of the group.'
                )}
              </dd>
            </div>
            <div>
              <dt>One service</dt>
              <dd>
                <a href={navigation.href('web-services')}>Choose it on the page of the service</a>
              </dd>
            </div>
          </dl>
        </section>
      )}
      <div className="page-columns page-columns--even">
        <section className="panel" aria-label="Connection">
          <div className="panel__header">
            <h2 className="panel__title">Connection</h2>
            {edit}
          </div>
          <dl className="web-service-facts">
            <CopyFact wide name="Endpoint" value={settings.endpoint} />
            <div>
              <dt>Protocol</dt>
              <dd>{protocolNames[settings.protocol]}</dd>
            </div>
            <div>
              <dt>Headers</dt>
              {settings.headers.map(({ name, value }) => (
                <dd key={name}>
                  {name} from <SecretName id={value.secretId} secrets={secrets} />
                </dd>
              ))}
              {!settings.headers.length && <dd>None</dd>}
            </div>
            <div>
              <dt>Certificates</dt>
              <dd>
                {settings.tls.mode === 'SystemTrust' ? (
                  systemAuthority
                ) : settings.tls.mode === 'Insecure' ? (
                  'None, the data is not encrypted'
                ) : (
                  <>
                    Own authority from{' '}
                    <SecretName id={settings.tls.certificate.secretId} secrets={secrets} />
                  </>
                )}
              </dd>
            </div>
          </dl>
        </section>
        {used && <DestinationUsers id={destination.id} groupName={groupName} />}
      </div>
    </>
  )
}

/** What is wrong and what the reader can do. An old state says nothing about now, so it has no notice. */
function FailureNotice({
  destination: { settings },
  delivery,
  secrets,
  edit,
  restore,
}: {
  destination: TelemetryDestination
  delivery: TelemetryDeliveryState
  secrets: SecretChoices
  edit: ReactNode
  restore: ReactNode
}) {
  const { navigation } = useAppServices()
  const now = useNow()
  const { reason, sinceUtc } = delivery
  if (!reason || isOld(delivery, now)) return null
  const sendsHeaders = settings.headers.length > 0
  const { title, action } = textsOf(reason, sendsHeaders)
  const headerSecrets = [...new Set(settings.headers.map(({ value }) => value.secretId))]
  const [header] = settings.headers
  const name =
    settings.headers.length === 1 && settings.tls.mode !== 'CustomCa'
      ? secrets.nameOf(header.value.secretId)
      : undefined
  const help = helpOf(reason, sendsHeaders, name ? { name, key: header.value.key } : undefined)
  const button = {
    edit,
    // With several secrets it is not known which one is wrong; the card below links to each.
    // A secret that the reader cannot see has no page for them.
    'open-secret': headerSecrets.length === 1 && secrets.nameOf(headerSecrets[0]) && (
      <a
        className="button"
        href={navigation.resourceHref({
          resourceTypeId: secretType,
          resourceId: headerSecrets[0],
        })}
      >
        Open secret
      </a>
    ),
    'restore-access': restore,
  }
  return (
    <Notice tone="error" announce={false}>
      <div className="telemetry-failure">
        <div>
          <strong>{title}</strong>
          <p>
            {sinceUtc && `Since ${clockTime(sinceUtc, now)}. `}
            {help}
          </p>
        </div>
        {action && button[action]}
      </div>
    </Notice>
  )
}

function DeliveryBySignal({
  delivery,
  sendsHeaders,
}: {
  delivery: TelemetryDestination['delivery']
  sendsHeaders: boolean
}) {
  const now = useNow()
  const old = Boolean(delivery && isOld(delivery, now))
  const signals = (Object.keys(signalNames) as TelemetrySignal[]).flatMap((signal) => {
    const state = delivery?.[signal]
    return state ? [{ signal, state }] : []
  })
  return (
    <section className="panel" aria-label="Delivery">
      <h2 className="panel__title">Delivery</h2>
      <p className="field__hint">{deliveryMeaning}</p>
      {signals.length ? (
        <DataTable
          label="Delivery by signal"
          items={signals}
          itemKey={({ signal }) => signal}
          columns={[
            { id: 'signal', label: 'Signal', render: ({ signal }) => signalNames[signal] },
            {
              id: 'state',
              label: 'State',
              render: ({ state }) => (
                <>
                  <StateBadge state={state} old={old} />
                  <FailureReason state={state} sendsHeaders={sendsHeaders} />
                </>
              ),
            },
            {
              id: 'accepted',
              label: 'Last accepted',
              render: ({ state }) => <LastAccepted at={state.lastAcceptedAtUtc} />,
            },
          ]}
        />
      ) : (
        <p>vPole has not read the state yet.</p>
      )}
      {old && (
        <Notice announce={false}>
          <strong>
            This is the state from {clockTime(delivery!.checkedAtUtc!, now)},{' '}
            {relativeTime(Date.parse(delivery!.checkedAtUtc!), now)}.
          </strong>{' '}
          vPole cannot read the collector now. Data may still arrive.
        </Notice>
      )}
    </section>
  )
}

function LastAccepted({ at }: { at: string | null }) {
  const now = useNow()
  // The state begins again with other settings, so an earlier delivery is not known here.
  if (!at) return 'Nothing yet with these settings'
  return (
    <time dateTime={at} title={new Date(at).toLocaleString()}>
      {now - Date.parse(at) < 60_000 ? 'less than a minute ago' : clockTime(at, now)}
    </time>
  )
}
