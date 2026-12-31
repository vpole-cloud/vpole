// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, DataTable, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { ClusterGate } from './ClusterGate'
import { addressesInput, addressesOf, readLabels, type AddressesDraft } from './model'
import { clusterView } from './pages'
import { isDomainInUse, refusalText } from './refusals'
import type { Cluster } from './types'
import { useClusterWrites } from './useClusters'

const title = 'Public addresses'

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
  // Only what the reader changed: a change that somebody else saves meanwhile appears in the other fields.
  const [edited, setEdited] = useState<Partial<AddressesDraft>>({})
  const draft = { ...stored, ...edited }
  const dirty = (Object.keys(edited) as (keyof AddressesDraft)[]).some(
    (name) => draft[name] !== stored[name],
  )
  useUnsavedChanges(dirty, title)
  const change = (values: Partial<AddressesDraft>) => {
    setEdited((current) => ({ ...current, ...values }))
    writes.clearError()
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
        if (!input || !dirty) return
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
                onChange={(event) => change({ baseDomain: event.target.value })}
              />
            </Field>
          </div>
          {inUse && (
            <Button onClick={() => change({ baseDomain: stored.baseDomain })}>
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
                onChange={(event) => change({ ingressClass: event.target.value })}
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
                onChange={(event) => change({ issuer: event.target.value })}
              />
            </Field>
          </div>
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
                    onChange={(event) => change({ namespace: event.target.value })}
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
                    onChange={(event) => change({ labels: event.target.value })}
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
                  onChange={(event) => change({ cidr: event.target.value })}
                />
              </Field>
            )}
          </div>
          <Button
            variant="link"
            onClick={() => change({ source: draft.source === 'Pod' ? 'Cidr' : 'Pod' })}
          >
            {draft.source === 'Pod'
              ? 'Use an address range (CIDR) instead'
              : 'Use the labels of the pods instead'}
          </Button>
        </section>
      </fieldset>
      <div className="row-actions">
        <Button type="submit" variant="primary" disabled={!input || !dirty || writes.busy}>
          {writes.busy ? 'Saving…' : 'Save'}
        </Button>
        <a className="button" href={navigation.href(clusterView)}>
          Cancel
        </a>
      </div>
    </form>
  )
}
