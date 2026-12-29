// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { reasonTexts } from '../src/modules/telemetry/texts'
import type {
  ResourceTelemetry,
  TelemetryDestination,
  TelemetryDestinationUser,
  TelemetryGroupServices,
  TelemetryReason,
  TelemetrySignals,
} from '../src/modules/telemetry/types'
import {
  defaultUser,
  delivering,
  deliveryState,
  failing,
  groupDefault,
  minutesAgo,
  noData,
  seen,
  serviceTelemetry,
  serviceUser,
  signalsOf,
  telemetryBinding,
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

/** The part of the state of a destination that a service or a default uses. */
const stateFor = ({ delivery }: TelemetryDestination, signals: TelemetrySignals) =>
  deliveryState(
    {
      ...(signals.logs && delivery?.logs && { logs: delivery.logs }),
      ...(signals.metrics && delivery?.metrics && { metrics: delivery.metrics }),
      ...(signals.traces && delivery?.traces && { traces: delivery.traces }),
    },
    delivery?.checkedAtUtc ?? undefined,
  )

/** One destination for each state of the delivery. With much content also one for every reason. */
export const telemetryExamples = ({
  applications,
  data,
  services,
  postgres,
  redis,
  seaweedFS,
  source,
  many,
}: {
  applications: Group
  data: Group
  services: readonly Named[]
  postgres: readonly Named[]
  redis: readonly Named[]
  seaweedFS: readonly Named[]
  source: { id: string; repository: { displayUrl: string } }
  many: boolean
}) => {
  const [checkout, payments, storefront] = services
  const [orders] = postgres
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

  const defaults = destinations.flatMap((destination) =>
    users[destination.id].flatMap((user) =>
      user.kind === 'GroupDefault'
        ? groupDefault(user.resourceGroupId, seen(destination), {
            signals: user.signals,
            delivery: stateFor(destination, user.signals),
          })
        : [],
    ),
  )

  const [cache] = redis
  const bindable = [
    ...services.map((resource) => ({ type: 'pole/web-service', resource })),
    ...postgres.map((resource) => ({ type: 'pole/postgresql', resource })),
    ...redis.map((resource) => ({ type: 'pole/redis', resource })),
    ...seaweedFS.map((resource) => ({ type: 'pole/seaweedfs', resource })),
  ]
  const choiceOf = (type: string, resource: Named): ResourceTelemetry => {
    if (resource === cache)
      return serviceTelemetry(type, resource.id, {
        binding: telemetryBinding({ kind: 'OptedOut' }),
        effective: { kind: 'OptedOut' },
      })
    const own = destinations.find(({ id }) =>
      users[id].some((user) => user.kind === 'Resource' && user.resourceId === resource.id),
    )
    const fromGroup = defaults.find((item) => item.resourceGroupId === resource.resourceGroupId)
    const target = own ?? destinations.find(({ id }) => id === fromGroup?.destination.id)
    if (!target) return serviceTelemetry(type, resource.id)
    const signals =
      users[target.id].find((user) => user.kind === 'Resource' && user.resourceId === resource.id)
        ?.signals ?? signalsOf(type)
    return serviceTelemetry(type, resource.id, {
      binding: own
        ? telemetryBinding({ kind: 'Destination', destination: seen(own), signals })
        : null,
      effective: {
        kind: 'Delivered',
        destination: seen(target),
        signals,
        source: own ? 'Resource' : 'ResourceGroup',
        delivery: stateFor(target, signals),
      },
      // Its application sets its own headers and lost the one of vPole.
      droppedWithoutHeader:
        resource === storefront
          ? {
              logs: { count: 310, sinceUtc: minutesAgo(67), lastAtUtc: minutesAgo(1) },
              metrics: null,
              traces: { count: 1240, sinceUtc: minutesAgo(65), lastAtUtc: minutesAgo(1) },
            }
          : null,
    })
  }
  const choices = bindable.map(({ type, resource }) => choiceOf(type, resource))

  const servicesOf = (groupId: string): TelemetryGroupServices => {
    const part = (accepts: (choice: ResourceTelemetry) => boolean) => {
      const found = bindable
        .filter(
          ({ resource }, index) => resource.resourceGroupId === groupId && accepts(choices[index]),
        )
        .sort((one, other) => one.resource.name.localeCompare(other.resource.name))
      return {
        count: found.length,
        first: found.slice(0, 10).map(({ type, resource }) => ({
          resourceType: type,
          resourceId: resource.id,
          name: resource.name,
        })),
      }
    }
    return {
      followDefault: part(({ binding }) => !binding),
      ownDestination: part(({ binding }) => binding?.delivery.kind === 'Destination'),
      optedOut: part(({ binding }) => binding?.delivery.kind === 'OptedOut'),
    }
  }
  return { destinations, users, defaults, choices, servicesOf }
}
