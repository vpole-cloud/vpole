// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { Plugin } from 'vite'

export declare const uiTestAuthMarker: string
export declare const uiTestMarkers: string[]
export declare const rejectTestModules: (root: string) => Plugin
