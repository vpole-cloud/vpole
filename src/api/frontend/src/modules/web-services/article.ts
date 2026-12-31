// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GuideArticle } from '../../shell/articles'

export const webServicesArticle: GuideArticle = {
  id: 'web-services',
  title: 'Web services',
  summary: 'Run an application from a container image or from your code',
  group: 'Applications',
  viewId: 'web-services',
  words: [
    'API',
    'website',
    'domain',
    'hostname',
    'Docker',
    'GitHub',
    'deploy',
    'rollback',
    'health check',
    'port',
    'worker',
    'background',
    'queue',
    'logs',
  ],
  load: () => import('./guide/web-services.md'),
}
