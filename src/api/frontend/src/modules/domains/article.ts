// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { GuideArticle } from '../../shell/articles'

export const publicAddressesArticle: GuideArticle = {
  id: 'public-addresses',
  title: 'Public addresses and domains',
  summary: 'Open a web service to the internet and give it a name',
  group: 'Applications',
  viewId: 'domains',
  words: ['hostname', 'DNS', 'HTTPS', 'certificate', 'alias', 'URL', 'domain zone'],
  load: () => import('./guide/public-addresses.md'),
}
