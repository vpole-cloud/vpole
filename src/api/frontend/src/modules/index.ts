// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { createAppRegistry } from '../shell/moduleRegistry'
import { tenantsModule } from './tenants/TenantsModule'
import { guideModule } from './guide/GuideModule'
import { gitOpsModule } from './gitops/GitOpsModule'
import { backupsModule } from './backups/BackupsModule'
import {
  domainsModule,
  integrationsModule,
  overviewModule,
  resourceGroupsModule,
  storageModule,
} from './platform/PlatformModules'
import { webServicesModule } from './web-services/WebServicesModule'
import { functionsModule } from './functions/FunctionsModule'
import { postgresModule } from './postgres/PostgresModule'
import { seaweedFSModule } from './seaweedfs/SeaweedFSModule'
import { redisModule } from './redis/RedisModule'
import { secretModule } from './secrets/SecretModule'
import { telemetryModule } from './telemetry/TelemetryModule'
import { clusterModule } from './cluster/ClusterModule'
import { computeProfilesModule } from './compute-profiles/ComputeProfilesModule'
import { auditModule } from './audit/AuditModule'

// All modules are trusted, statically bundled contributions. This is the only composition root.
export const appRegistry = createAppRegistry([
  overviewModule,
  tenantsModule,
  resourceGroupsModule,
  webServicesModule,
  functionsModule,
  postgresModule,
  redisModule,
  seaweedFSModule,
  domainsModule,
  secretModule,
  integrationsModule,
  gitOpsModule,
  backupsModule,
  telemetryModule,
  auditModule,
  clusterModule,
  computeProfilesModule,
  storageModule,
  guideModule,
])
