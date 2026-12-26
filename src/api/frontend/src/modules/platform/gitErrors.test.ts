// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { expect, it } from 'vitest'
import { ApiError } from '../../api/transport'
import { gitActionError } from './gitErrors'

const source = (name: string, manifestDirectory = 'manifests') => ({
  id: name,
  displayUrl: `https://github.com/acme/${name}`,
  externalRepositoryId: '9001',
  branch: 'main',
  manifestDirectory,
})
const refused = (problem: Record<string, unknown>) => {
  const error = new ApiError('The title', 409, {}, 'git-providers.connections.has-gitops-sources')
  error.problem = problem
  return error
}

it('names the GitOps sources that keep a connection', () => {
  expect(gitActionError(refused({ sources: [source('shop')], sourceCount: 1 }))).toBe(
    'GitOps still reads through this connection: acme/shop (main, manifests). On the GitOps page, move each source to another repository or detach it from Git. Then disconnect.',
  )
  expect(gitActionError(refused({ sources: [source('shop', '')], sourceCount: 1 }))).toContain(
    'acme/shop (main, the whole repository).',
  )
})

it('counts the sources that the answer leaves out', () => {
  const sources = ['a', 'b', 'c', 'd', 'e'].map((name) => source(name))
  expect(gitActionError(refused({ sources, sourceCount: 7 }))).toContain(
    'acme/d (main, manifests), acme/e (main, manifests) and 2 more. On the GitOps page',
  )
})

it('says only that sources exist when the answer does not name them', () => {
  expect(gitActionError(refused({ connectionId: 'connection' }))).toBe(
    'GitOps still reads through this connection. On the GitOps page, move its sources to another repository or detach them from Git. Then disconnect.',
  )
})

it('keeps the message of every other error', () => {
  expect(
    gitActionError(new ApiError('Unlink source repositories', 409, {}, 'git-providers.other')),
  ).toBe('Unlink source repositories')
  expect(gitActionError(new Error('Offline'))).toBe('Offline')
  expect(gitActionError(null)).toBe('')
})
