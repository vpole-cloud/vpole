// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { consoleConfig } from '../config/consoleConfig'

/** Whether the console connects to the realtime hub. The ui-test build lets each test decide. */
export const realtimeEnabled = (): boolean => consoleConfig().realtimeEnabled
