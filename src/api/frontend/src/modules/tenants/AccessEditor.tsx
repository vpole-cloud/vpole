// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useRef } from 'react'
import type { TenantRole } from '../../api/types'
import { Button, Field } from '../../ui/components'
import { maxGroupRoles, type GroupChoice } from './access'
import type { AssignedRoles, ResourceGroupRole } from './types'

const tenantRoles: TenantRole[] = ['Viewer', 'Member', 'Admin', 'Owner']
/** A group role is never Owner; ownership is tenant-wide. */
const groupRoles: TenantRole[] = ['Viewer', 'Member', 'Admin']
/**
 * Edits a tenant-wide role or none, and a role in each chosen group. The roles add up: in a group the
 * higher of the tenant-wide role and the group's role applies.
 */
export function AccessEditor({
  value,
  groups,
  canManageOwners,
  disabled,
  onChange,
}: {
  value: AssignedRoles
  groups: GroupChoice[]
  canManageOwners: boolean
  disabled: boolean
  onChange: (value: AssignedRoles) => void
}) {
  const rows = value.resourceGroupRoles
  const used = new Set(rows.map((item) => item.resourceGroupId))
  const unused = groups.filter((group) => !used.has(group.id))
  const known = new Set(groups.map((group) => group.id))
  const setRows = (resourceGroupRoles: ResourceGroupRole[]) =>
    onChange({ ...value, resourceGroupRoles })
  const add = useRef<HTMLButtonElement>(null)
  return (
    <fieldset className="access-editor" disabled={disabled}>
      <legend>Access</legend>
      <Field label="Tenant-wide role">
        <select
          value={value.role ?? ''}
          onChange={(event) =>
            onChange({ ...value, role: (event.target.value || null) as TenantRole | null })
          }
        >
          <option value="">None: selected groups only</option>
          {tenantRoles
            .filter((item) => canManageOwners || item !== 'Owner' || value.role === 'Owner')
            .map((item) => (
              <option key={item} value={item} disabled={item === 'Owner' && !canManageOwners}>
                {item}
              </option>
            ))}
        </select>
      </Field>
      {rows.map((row, index) => (
        // A row's group is unique in the editor, so it keys the row through removals.
        <div className="access-editor__group" key={row.resourceGroupId || `row-${index}`}>
          <Field label={`Group ${index + 1}`} required>
            <select
              value={row.resourceGroupId}
              onChange={(event) =>
                setRows(
                  rows.map((item, at) =>
                    at === index ? { ...item, resourceGroupId: event.target.value } : item,
                  ),
                )
              }
            >
              {!row.resourceGroupId && <option value="">Choose a group</option>}
              {row.resourceGroupId && !known.has(row.resourceGroupId) && (
                <option value={row.resourceGroupId}>Unlisted group</option>
              )}
              {groups
                .filter((group) => group.id === row.resourceGroupId || !used.has(group.id))
                .map((group) => (
                  <option key={group.id} value={group.id}>
                    {group.name}
                  </option>
                ))}
            </select>
          </Field>
          <Field label={`Role in group ${index + 1}`}>
            <select
              value={row.role}
              onChange={(event) =>
                setRows(
                  rows.map((item, at) =>
                    at === index ? { ...item, role: event.target.value as TenantRole } : item,
                  ),
                )
              }
            >
              {groupRoles.map((item) => (
                <option key={item}>{item}</option>
              ))}
            </select>
          </Field>
          <Button
            onClick={() => {
              setRows(rows.filter((_, at) => at !== index))
              // The removed button takes focus with it; keep it in the editor.
              add.current?.focus()
            }}
          >
            Remove group {index + 1}
          </Button>
        </div>
      ))}
      <Button
        ref={add}
        disabled={!unused.length || rows.length >= maxGroupRoles}
        onClick={() => setRows([...rows, { resourceGroupId: unused[0]!.id, role: 'Viewer' }])}
      >
        Add group role
      </Button>
    </fieldset>
  )
}
