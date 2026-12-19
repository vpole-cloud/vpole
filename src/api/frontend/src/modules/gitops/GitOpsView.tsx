// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ResourceWorkspace } from '../../ui/ResourceWorkspace'
import { TenantAccessGate } from '../../ui/TenantAccessGate'
import { sections } from './model'
import { GitOpsCatalog } from './GitOpsCatalog'
import { NewSource } from './NewSource'
import { GitOpsResourceView } from './GitOpsResourceView'
import { gitOpsPermissions } from './permissions'
export function GitOpsView() {
  return (
    <TenantAccessGate title="GitOps sources" permission={gitOpsPermissions.read}>
      <ResourceWorkspace
        id="gitops"
        label="GitOps sources"
        newLabel="New source"
        sections={sections}
        defaultSection="overview"
        Catalog={GitOpsCatalog}
        Create={NewSource}
        Resource={GitOpsResourceView}
        createPermission={gitOpsPermissions.manage}
      />
    </TenantAccessGate>
  )
}
