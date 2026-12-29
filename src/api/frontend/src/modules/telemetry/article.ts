// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GuideArticle } from '../../shell/articles'

export const telemetryArticle: GuideArticle = {
  id: 'telemetry',
  title: 'Telemetry',
  summary: 'Send logs, metrics and traces of your services to a monitoring system',
  group: 'Applications',
  viewId: 'telemetry',
  words: [
    'OpenTelemetry',
    'OTLP',
    'Prometheus',
    'monitoring',
    'observability',
    'destination',
    'spans',
    'x-vpole-deployment',
  ],
  load: () => import('./guide/telemetry.md'),
}
