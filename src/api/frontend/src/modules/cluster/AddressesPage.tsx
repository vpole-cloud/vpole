// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useSettingsDraft } from '../../hooks/useSettingsDraft'
import { useAppServices } from '../../shell/AppContext'
import { Button, DataTable, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { ConflictQuestion } from '../../ui/Settings'
import { ClusterGate } from './ClusterGate'
import { addressesInput, addressesOf, describePods, readLabels, type IngressPods } from './model'
import { clusterView } from './pages'
import { isDomainInUse, refusalText } from './refusals'
import type { Cluster } from './types'
import { useClusterWrites } from './useClusters'

const title = 'Public addresses'

type SettingName = 'baseDomain' | 'ingressClass' | 'issuer' | 'pods'

export function AddressesPage() {
  return (
    <ClusterGate
      title={title}
      description="Without these settings every application stays private."
    >
      {(cluster) => <AddressesForm key={cluster.id} cluster={cluster} />}
    </ClusterGate>
  )
}

function AddressesForm({ cluster }: { cluster: Cluster }) {
  const { navigation } = useAppServices()
  const writes = useClusterWrites()
  const stored = addressesOf(cluster)
  const { source, namespace, labels, cidr } = stored
  const settings = useSettingsDraft<SettingName>({
    resource: { name: title, revision: cluster.revision },
    saved: {
      baseDomain: stored.baseDomain,
      ingressClass: stored.ingressClass,
      issuer: stored.issuer,
      // One setting, so that a namespace of one person is never saved with the labels of another one.
      pods: JSON.stringify({ source, namespace, labels, cidr }),
    },
    editable: true,
  })
  const pods = JSON.parse(settings.valueOf('pods')) as IngressPods
  const draft = {
    baseDomain: settings.valueOf('baseDomain'),
    ingressClass: settings.valueOf('ingressClass'),
    issuer: settings.valueOf('issuer'),
    ...pods,
  }
  const change = (name: SettingName, value: string) => {
    settings.change(name, value)
    writes.clearError()
  }
  const changePods = (values: Partial<IngressPods>) =>
    change('pods', JSON.stringify({ ...pods, ...values }))
  const conflict = (name: SettingName, label = 'this') => {
    if (!settings.conflicts.includes(name)) return null
    const value = name === 'pods' ? describePods(stored) : stored[name]
    return (
      <ConflictQuestion
        text={
          value
            ? `Somebody changed ${label} to “${value}” while you edited it.`
            : `Somebody removed ${label} while you edited it.`
        }
        server="Use the new value"
        mine="Keep mine"
        onResolve={(keep) => {
          settings.resolve(name, keep)
          writes.clearError()
        }}
      />
    )
  }
  const input = addressesInput(draft)
  const inUse = isDomainInUse(writes.error)
  const refusal = refusalText(writes.error)
  const wrongLabels = Boolean(draft.labels.trim()) && !readLabels(draft.labels)
  const domain = (inUse ? stored.baseDomain : draft.baseDomain).trim()
  return (
    <form
      className="page-form"
      onSubmit={(event) => {
        event.preventDefault()
        if (!input || !settings.dirty) return
        if (settings.conflicts.length)
          return event.currentTarget.querySelector<HTMLElement>('.setting-conflict button')?.focus()
        void writes.update(cluster, { addresses: input }, () =>
          navigation.goTo(clusterView, undefined, { replace: true }),
        )
      }}
    >
      {refusal && (
        <Notice tone="error">
          <strong>Nothing was saved</strong>
          <p>
            {inUse
              ? 'The base domain is in use. The other changes are still in the form.'
              : refusal}
          </p>
        </Notice>
      )}
      <fieldset className="plain-fieldset page-form" disabled={writes.busy}>
        <section className="panel">
          <h2 className="panel__title">Domain</h2>
          <RequiredFieldsNote />
          <div className="field-pair">
            <Field
              label="Base domain"
              hint="Applications get names under it."
              note={
                inUse && (
                  <span className="field-error">
                    Tenants already have addresses under {stored.baseDomain}, so the domain cannot
                    change.
                  </span>
                )
              }
            >
              <input
                className="field__control"
                required
                autoComplete="off"
                autoCapitalize="none"
                spellCheck={false}
                placeholder="apps.example.com"
                value={draft.baseDomain}
                aria-invalid={inUse}
                onChange={(event) => change('baseDomain', event.target.value)}
              />
            </Field>
          </div>
          {conflict('baseDomain')}
          {inUse && (
            <Button onClick={() => change('baseDomain', stored.baseDomain)}>
              Use {stored.baseDomain} again
            </Button>
          )}
          {domain && (
            <>
              <h3 className="cluster-form__records">DNS records</h3>
              <p className="field__hint">
                Create them at your DNS provider. vPole does not check them.
              </p>
              <DataTable
                label="DNS records"
                items={[
                  { name: domain, value: 'Public IP address of the cluster' },
                  { name: `*.${domain}`, value: 'The same address' },
                ]}
                itemKey={({ name }) => name}
                columns={[
                  { id: 'type', label: 'Type', render: () => 'A' },
                  { id: 'name', label: 'Name', render: ({ name }) => <code>{name}</code> },
                  { id: 'value', label: 'Value', render: ({ value }) => value },
                ]}
              />
            </>
          )}
        </section>
        <section className="panel">
          <h2 className="panel__title">Ingress and certificates</h2>
          <div className="field-pair">
            <Field
              label="Ingress class"
              hint="The IngressClass of the controller that receives public requests."
            >
              <input
                className="field__control"
                required
                maxLength={253}
                autoComplete="off"
                spellCheck={false}
                value={draft.ingressClass}
                onChange={(event) => change('ingressClass', event.target.value)}
              />
            </Field>
            <Field
              label="Certificate issuer"
              hint="The ClusterIssuer of cert-manager that signs the certificates."
            >
              <input
                className="field__control"
                required
                maxLength={253}
                autoComplete="off"
                spellCheck={false}
                value={draft.issuer}
                onChange={(event) => change('issuer', event.target.value)}
              />
            </Field>
          </div>
          {conflict('ingressClass', 'Ingress class')}
          {conflict('issuer', 'Certificate issuer')}
        </section>
        <section className="panel">
          <h2 className="panel__title">Ingress controller pods</h2>
          <p className="field__hint">
            Network rules let only these pods reach a public application. With wrong values public
            applications do not answer.
          </p>
          <div className="field-stack">
            {draft.source === 'Pod' ? (
              <>
                <Field label="Namespace">
                  <input
                    className="field__control"
                    required
                    maxLength={63}
                    autoComplete="off"
                    spellCheck={false}
                    value={draft.namespace}
                    onChange={(event) => changePods({ namespace: event.target.value })}
                  />
                </Field>
                <Field
                  label="Pod labels"
                  hint="One label per line."
                  note={
                    wrongLabels && (
                      <span className="field-error">
                        Write each label once, as name=value on its own line.
                      </span>
                    )
                  }
                >
                  <textarea
                    className="field__control cluster-form__code"
                    required
                    rows={4}
                    spellCheck={false}
                    placeholder="app.kubernetes.io/name=traefik"
                    value={draft.labels}
                    aria-invalid={wrongLabels}
                    onChange={(event) => changePods({ labels: event.target.value })}
                  />
                </Field>
              </>
            ) : (
              <Field label="Address range" hint="In CIDR form, such as 192.0.2.0/24.">
                <input
                  className="field__control"
                  required
                  autoComplete="off"
                  spellCheck={false}
                  value={draft.cidr}
                  onChange={(event) => changePods({ cidr: event.target.value })}
                />
              </Field>
            )}
          </div>
          <Button
            variant="link"
            onClick={() => changePods({ source: draft.source === 'Pod' ? 'Cidr' : 'Pod' })}
          >
            {draft.source === 'Pod'
              ? 'Use an address range (CIDR) instead'
              : 'Use the labels of the pods instead'}
          </Button>
          {conflict('pods')}
        </section>
      </fieldset>
      <div className="row-actions">
        <Button type="submit" variant="primary" disabled={!input || !settings.dirty || writes.busy}>
          {writes.busy ? 'Saving…' : 'Save'}
        </Button>
        <a className="button" href={navigation.href(clusterView)}>
          Cancel
        </a>
      </div>
    </form>
  )
}
