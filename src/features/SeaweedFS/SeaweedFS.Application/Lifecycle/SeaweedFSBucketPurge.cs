// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.SeaweedFS.Application.Lifecycle;

public sealed record PurgeSeaweedFSBucketDataRequest(
    string TenantId,
    string SeaweedFSId,
    string BucketId,
    string BucketName
);

public sealed record SeaweedFSBucketDataPurged;

public sealed record SeaweedFSBucketPurgeRetryableFailure(
    string Code
);

public union PurgeSeaweedFSBucketDataOutcome(SeaweedFSBucketDataPurged, SeaweedFSBucketPurgeRetryableFailure);

public delegate Task<PurgeSeaweedFSBucketDataOutcome> PurgeSeaweedFSBucketData(
    PurgeSeaweedFSBucketDataRequest request,
    CancellationToken cancellationToken = default);
