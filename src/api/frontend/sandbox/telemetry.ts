// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { reasonTexts } from '../src/modules/telemetry/texts'
import type {
  TelemetryDestination,
  TelemetryDestinationUser,
  TelemetryReason,
} from '../src/modules/telemetry/types'
import {
  defaultUser,
  delivering,
  deliveryState,
  failing,
  minutesAgo,
  noData,
  serviceUser,
  telemetryDestination,
  usageOf,
} from '../ui-tests/support/telemetry'

interface Named {
  id: string
  name: string
  resourceGroupId: string
}
interface Group {
  id: string
  defaultIsolationScopeId: string
}

/** One destination for each state of the delivery. With much content also one for every reason. */
export const telemetryExamples = ({
  applications,
  data,
  services: [checkout, payments, storefront],
  postgres: [orders],
  source,
  many,
}: {
  applications: Group
  data: Group
  services: readonly Named[]
  postgres: readonly Named[]
  source: { id: string; repository: { displayUrl: string } }
  many: boolean
}) => {
  /** The users of each destination that the reader may see. */
  const users: Record<string, TelemetryDestinationUser[]> = {}
  const example = (
    id: string,
    changes: Partial<TelemetryDestination> = {},
    usedBy: TelemetryDestinationUser[] = [],
    hiddenUsers = false,
  ) => {
    users[id] = usedBy
    return telemetryDestination(id, {
      isolationScopeId: applications.defaultIsolationScopeId,
      usedBy: usageOf(usedBy, hiddenUsers),
      ...changes,
    })
  }
  const settings = (endpoint: string, sendsHeaders = true) => {
    const usual = telemetryDestination('').settings
    return { ...usual, endpoint, headers: sendsHeaders ? usual.headers : [] }
  }
  const elsewhere = {
    resourceGroupId: data.id,
    isolationScopeId: data.defaultIsolationScopeId,
  }

  const destinations = [
    example(
      'otlp-main',
      {
        name: 'main-otlp',
        delivery: deliveryState({ logs: delivering(), metrics: delivering(), traces: noData() }),
      },
      [defaultUser(applications.id), serviceUser('pole/postgresql', orders)],
    ),
    // Its signals fail for different reasons.
    example(
      'otlp-payments',
      {
        name: 'payments-otlp',
        settings: { ...settings('https://telemetry.example.org:4317'), protocol: 'Grpc' },
        delivery: deliveryState({
          logs: failing('RequestRefused'),
          metrics: failing('RateLimited', 17),
          traces: delivering(),
        }),
      },
      [serviceUser('pole/web-service', payments), serviceUser('pole/web-service', storefront)],
    ),
    example('otlp-staging', {
      ...elsewhere,
      name: 'staging-otlp',
      settings: settings('https://staging-otlp.example.net', false),
    }),
    // vPole has not read the collector for a while.
    example(
      'otlp-archive',
      {
        ...elsewhere,
        name: 'archive-otlp',
        settings: settings('https://archive.example.net/otlp'),
        delivery: deliveryState(
          { logs: { ...delivering(), lastAcceptedAtUtc: minutesAgo(45) } },
          minutesAgo(45),
        ),
        gitOps: {
          sourceId: source.id,
          sourceUrl: source.repository.displayUrl,
          blocker: null,
          pendingRemoval: false,
          configurationApplied: true,
        },
      },
      [serviceUser('pole/web-service', checkout, { logs: true, metrics: false, traces: false })],
    ),
    example(
      'otlp-shared',
      {
        name: 'shared-otlp',
        settings: settings('https://shared.example.net'),
        delivery: deliveryState({ metrics: failing('NoAnswer') }),
      },
      [],
      true,
    ),
    ...(many ? (Object.keys(reasonTexts) as TelemetryReason[]) : []).map((reason) =>
      example(
        `otlp-${reason.toLowerCase()}`,
        {
          settings: settings('https://otlp.example.net', reason !== 'CredentialsRejected'),
          delivery: deliveryState({ logs: failing(reason) }),
        },
        [serviceUser('pole/web-service', checkout)],
      ),
    ),
    ...Array.from({ length: many ? 30 : 0 }, (_, index) => example(`otlp-team-${index + 1}`)),
  ].sort((one, other) => one.name.localeCompare(other.name))
  return { destinations, users }
}
