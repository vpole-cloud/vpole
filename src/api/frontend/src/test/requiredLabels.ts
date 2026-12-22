// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** The labels of the visible fields that carry the required mark, in reading order. */
export const requiredLabels = (container: Element) =>
  [...container.querySelectorAll('label.field')]
    .filter((field) => !field.closest('[hidden]') && field.querySelector('.field__required'))
    .map((field) => field.querySelector('.field__label')!.textContent)
