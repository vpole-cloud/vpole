// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ChoiceCards, type Choice } from '../../ui/ChoiceCards'
import { Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { SecretValueField } from '../secrets/SecretValueField'
import type { ConnectionKind } from './types'
import type { useConnectionDraft } from './useConnectionDraft'

const kept =
  'Stored encrypted and never shown again. It is cleared when you are away for five minutes.'

export function ConnectionFields({
  question,
  choices,
  draft,
}: {
  question: string
  choices: readonly Choice<ConnectionKind>[]
  draft: ReturnType<typeof useConnectionDraft>
}) {
  const { kind } = draft
  return (
    <>
      <h2>{question}</h2>
      <ChoiceCards label={question} choices={choices} value={kind} onChange={draft.choose} />
      {kind && kind !== 'InCluster' && (
        <>
          <RequiredFieldsNote />
          {draft.cleared && (
            <Notice>
              The {kind === 'Kubeconfig' ? 'kubeconfig' : 'token'} was cleared because you were away
              from this window for 5 minutes. Enter it again.
            </Notice>
          )}
          <div className="field-stack">
            {kind === 'ServiceAccount' && (
              <>
                <Field label="Address of the API server">
                  <input
                    className="field__control"
                    type="url"
                    placeholder="https://kubernetes.example.com:6443"
                    required
                    autoComplete="off"
                    value={draft.serverUrl}
                    onChange={(event) => draft.setServerUrl(event.target.value)}
                  />
                </Field>
                <Field
                  label="Certificate of the API server"
                  hint="The certificate authority of the cluster, in Base64."
                >
                  <textarea
                    className="field__control cluster-form__code"
                    rows={4}
                    required
                    autoComplete="off"
                    spellCheck={false}
                    value={draft.certificate}
                    onChange={(event) => draft.setCertificate(event.target.value)}
                  />
                </Field>
              </>
            )}
            <div className="cluster-form__secret">
              <SecretValueField
                key={kind}
                row={draft.row}
                label={kind === 'Kubeconfig' ? 'Kubeconfig' : 'Token'}
                name={kind === 'Kubeconfig' ? 'kubeconfig' : 'token'}
                hint={kind === 'Kubeconfig' ? `Paste the whole file. ${kept}` : kept}
                oneLine={kind === 'ServiceAccount'}
                neverShown
                onChange={draft.changeRow}
              />
            </div>
          </div>
        </>
      )}
    </>
  )
}
