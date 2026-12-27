// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fieldsFor } from '../modules/web-services/recipeDraft'
import { useEffect, useState } from 'react'
import { validationMessage } from '../api'
import type { SourceBuildConfiguration, SourceBuildRecipe } from '../types'
import { Button, ConfirmationDialog, Notice, Field, RequiredFieldsNote } from '../ui/components'

export function BuildRecipeForm({
  configuration,
  canWrite,
  busy,
  onSave,
  onDirtyChange,
}: {
  configuration: SourceBuildConfiguration
  canWrite: boolean
  busy: boolean
  onSave: (recipe: SourceBuildRecipe) => Promise<SourceBuildConfiguration>
  onDirtyChange: (dirty: boolean) => void
}) {
  const [fields, setFields] = useState(() => fieldsFor(configuration.recipe))
  const [saved, setSaved] = useState(() => JSON.stringify(fields))
  const [serverRecipe, setServerRecipe] = useState(() => JSON.stringify(configuration.recipe))
  const [failure, setFailure] = useState<unknown>(null)
  const [discarding, setDiscarding] = useState(false)
  const [reviewing, setReviewing] = useState(false)
  const dirty = JSON.stringify(fields) !== saved
  const currentRecipe = JSON.stringify(configuration.recipe)
  const current = fieldsFor(configuration.recipe)
  // A saved draft has nothing unsaved as soon as the server holds it, also while the page still reads.
  const settled = !dirty || JSON.stringify(current) === JSON.stringify(fields)
  const conflict = !settled && currentRecipe !== serverRecipe
  if (settled && currentRecipe !== serverRecipe) {
    setFields(current)
    setSaved(JSON.stringify(current))
    setServerRecipe(currentRecipe)
  }
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  return (
    <details data-testid={`build-recipe-${configuration.id}`} className="build-recipe">
      <summary>Dockerfile</summary>
      {conflict && (
        <Notice tone="error">
          The saved Dockerfile changed while this draft was open. Your draft is kept.
          <Button onClick={() => setReviewing(true)}>Review the saved Dockerfile</Button>
        </Notice>
      )}
      <p className="field__hint">
        The next build uses it, and a build that runs now does not. Its context is the root of the
        repository.
      </p>
      <form
        onSubmit={(event) => {
          event.preventDefault()
          if (!canWrite || busy || !dirty || conflict) return
          setFailure(null)
          const recipe = { dockerfile: fields.dockerfile }
          void onSave(recipe)
            .then((updated) => {
              const fields = fieldsFor(updated.recipe)
              setFields(fields)
              setSaved(JSON.stringify(fields))
              setServerRecipe(JSON.stringify(updated.recipe))
            })
            .catch(setFailure)
        }}
      >
        <RequiredFieldsNote />
        <fieldset className="web-service-form__fields" disabled={busy}>
          <Field label="Dockerfile" required>
            <textarea
              className="field__control field__control--textarea build-recipe__dockerfile"
              value={fields.dockerfile}
              readOnly={!canWrite}
              onChange={(event) => setFields({ dockerfile: event.target.value })}
            />
            {validationMessage(failure, 'recipe.dockerfile') && (
              <span className="field-error">{validationMessage(failure, 'recipe.dockerfile')}</span>
            )}
          </Field>
          {failure !== null && (
            <Notice tone="error">
              {failure instanceof Error ? failure.message : 'The Dockerfile could not be saved.'}
            </Notice>
          )}
          {canWrite && (
            <div className="row-actions">
              <Button type="submit" variant="primary" disabled={!dirty || busy || conflict}>
                Save Dockerfile
              </Button>
              <Button disabled={!dirty || busy} onClick={() => setDiscarding(true)}>
                Discard Dockerfile changes
              </Button>
            </div>
          )}
        </fieldset>
      </form>
      {discarding && (
        <ConfirmationDialog
          title="Discard the Dockerfile changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            setFields(current)
            setSaved(JSON.stringify(current))
            setServerRecipe(currentRecipe)
            setFailure(null)
            setDiscarding(false)
          }}
        >
          <p>Your unsaved Dockerfile changes will be lost.</p>
        </ConfirmationDialog>
      )}
      {reviewing && (
        <ConfirmationDialog
          title="Review the saved Dockerfile"
          confirmLabel="Keep my draft"
          onCancel={() => setReviewing(false)}
          onConfirm={() => {
            const baseline = JSON.parse(saved) as typeof fields
            const rebased = { ...current }
            for (const field of Object.keys(fields) as Array<keyof typeof fields>)
              if (fields[field] !== baseline[field]) rebased[field] = fields[field]
            setFields(rebased)
            setSaved(JSON.stringify(current))
            setServerRecipe(currentRecipe)
            setReviewing(false)
            setFailure(null)
          }}
        >
          <p>Current Dockerfile:</p>
          <pre>{configuration.recipe.dockerfile}</pre>
          <p>Your draft:</p>
          <pre>{fields.dockerfile}</pre>
          <p>Your draft replaces the saved Dockerfile when you save it.</p>
        </ConfirmationDialog>
      )}
    </details>
  )
}
