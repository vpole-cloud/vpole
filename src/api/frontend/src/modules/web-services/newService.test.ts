// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { describe, expect, it } from 'vitest'
import { changeSettings, emptyDraft } from './configurationDraft'
import {
  blankService,
  creationProblems,
  freeTechnicalName,
  isTechnicalName,
  longestServiceName,
  technicalNameOf,
} from './newService'

describe('a name made of the name of a repository', () => {
  it.each([
    ['Storefront.Web', 'storefront-web'],
    ['2026_reports', 'reports'],
    ['--api--', 'api'],
    ['магазин', ''],
    ['an-application-with-a-long-name-x', 'an-application-with-a-long-nam'],
    ['an-application-with-long-names-x', 'an-application-with-long-names'],
  ])('%s becomes %s', (text, name) => {
    const made = technicalNameOf(text, longestServiceName)
    expect(made).toBe(name)
    expect(made === '' || isTechnicalName(made, longestServiceName)).toBe(true)
  })

  it('does not end with a hyphen where it is cut', () => {
    expect(technicalNameOf('an-application-with-a-longer-x-y', 30)).toBe(
      'an-application-with-a-longer-x',
    )
    expect(technicalNameOf('an-application-with-a-longest-x', 30)).toBe(
      'an-application-with-a-longest',
    )
  })
})

it('gives a repository a technical name that nothing has yet', () => {
  expect(freeTechnicalName('app', 'main', [])).toBe('app')
  expect(freeTechnicalName('app', 'release/2', ['app'])).toBe('app-release-2')
  expect(freeTechnicalName('app', 'main', ['app', 'app-main'])).toBe('app-2')
  expect(freeTechnicalName('app', 'main', ['app', 'app-main', 'app-2'])).toBe('app-3')
  const long = 'a'.repeat(63)
  const numbered = freeTechnicalName(long, 'main', [long])
  expect(isTechnicalName(numbered)).toBe(true)
  expect(numbered).not.toBe(long)
})

it('needs an image only for a service that runs one', () => {
  expect(creationProblems('git', emptyDraft).settings).toEqual({})
  expect(Object.keys(creationProblems('image', emptyDraft).settings)).toEqual([
    'imageServer',
    'imageName',
  ])
  // The image that was typed before the reader chose Git does not stop the creation.
  const draft = changeSettings(blankService('image'), emptyDraft, { imageTag: '' })
  expect(creationProblems('git', draft).settings).toEqual({})
  expect(creationProblems('image', draft).settings.imageTag).toBe('This cannot be empty.')
})
