// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { needsComputeProfile } from '../modules/web-services/needsComputeProfile'
import { Field, RequiredFieldsNote } from '../ui/components'
import { PlacementFailure, PlacementStatus } from '../ui/PlacementSummary'
import { useEffect, useState } from 'react'
import type { AvailableComputeProfile, AvailableDeploymentTarget, WebService } from '../types'

interface WebServiceDeploymentsPanelProps {
  webService: WebService
  availableTargets: AvailableDeploymentTarget[]
  computeProfilesByTarget: Record<string, AvailableComputeProfile[]>
  canWrite: boolean
  onLoadComputeProfiles: (targetId: string) => Promise<AvailableComputeProfile[]>
  onUpdateDeployment: (
    id: string,
    deploymentId: string,
    input: { fixedReplicas: number; computeProfileId?: string },
  ) => Promise<unknown>
  /** Only while the reader may retry and the server accepts it. */
  onRetryDeployment?: (
    id: string,
    deploymentId: string,
    expectedDeploymentRevision: number,
    expectedOperation?: 'Apply' | 'Delete',
  ) => Promise<unknown>
}

export function WebServiceDeploymentsPanel({
  webService,
  availableTargets,
  computeProfilesByTarget,
  canWrite,
  onLoadComputeProfiles,
  onUpdateDeployment,
  onRetryDeployment,
}: WebServiceDeploymentsPanelProps) {
  const [retrying, setRetrying] = useState(false)
  const run = (action: Promise<unknown>) => {
    void action.catch(() => {})
  }

  useEffect(() => {
    webService.deployments.forEach((deployment) => {
      void onLoadComputeProfiles(deployment.deploymentTargetId)
    })
  }, [onLoadComputeProfiles, webService.deployments, webService.id])

  return (
    <section className="panel web-service-deployments">
      <div className="panel__header">
        <div>
          <p className="panel__eyebrow">Placement</p>
          <h2 className="panel__title">Physical deployments</h2>
        </div>
      </div>

      {canWrite && <RequiredFieldsNote />}
      <div className="list">
        {webService.deployments.map((deployment) => {
          const profiles = computeProfilesByTarget[deployment.deploymentTargetId] ?? []
          return (
            <article
              className="list-row"
              key={deployment.deploymentId}
              data-testid={`deployment-row-${deployment.deploymentId}`}
            >
              <div className="list-row__primary">
                <h3>
                  {availableTargets.find((target) => target.id === deployment.deploymentTargetId)
                    ?.displayName ?? deployment.deploymentTargetId}
                </h3>
                <p>
                  Generation {deployment.observedGeneration}/{deployment.desiredGeneration} ·{' '}
                  {deployment.fixedReplicas} fixed replicas
                </p>
              </div>
              <div className="list-row__secondary">
                <PlacementStatus placement={deployment} />
                <span className="list-row__meta">{deployment.compute.displayName}</span>
              </div>

              <PlacementFailure
                placement={deployment}
                busy={retrying}
                onRetry={
                  onRetryDeployment &&
                  (() => {
                    setRetrying(true)
                    run(
                      onRetryDeployment(
                        webService.id,
                        deployment.deploymentId,
                        deployment.deploymentRevision,
                        deployment.desiredOperation,
                      ).finally(() => setRetrying(false)),
                    )
                  })
                }
              />
              <div className="form-grid">
                <Field label="Fixed replicas" required>
                  <input
                    className="field__control"
                    disabled={!canWrite}
                    type="number"
                    min="1"
                    max="1000"
                    defaultValue={deployment.fixedReplicas}
                    onBlur={(event) => {
                      const fixedReplicas = Number(event.target.value)
                      if (fixedReplicas !== deployment.fixedReplicas && fixedReplicas > 0)
                        run(
                          onUpdateDeployment(webService.id, deployment.deploymentId, {
                            fixedReplicas,
                            computeProfileId: deployment.compute.profile.computeProfileId,
                          }),
                        )
                    }}
                  />
                </Field>
                <Field label="Compute profile" required={needsComputeProfile(profiles)}>
                  <select
                    className="field__control"
                    disabled={!canWrite}
                    defaultValue={deployment.compute.profile.computeProfileId}
                    onChange={(event) =>
                      run(
                        onUpdateDeployment(webService.id, deployment.deploymentId, {
                          fixedReplicas: deployment.fixedReplicas,
                          computeProfileId: event.target.value || undefined,
                        }),
                      )
                    }
                  >
                    <option value="">Target default</option>
                    {profiles.map((profile) => (
                      <option key={profile.id} value={profile.id}>
                        {profile.displayName}
                      </option>
                    ))}
                  </select>
                </Field>
              </div>

              <p className="field__hint">Manage hostnames in the Domains section.</p>
            </article>
          )
        })}
      </div>
    </section>
  )
}
