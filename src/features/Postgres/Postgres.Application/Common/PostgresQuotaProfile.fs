// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Features.Postgres.Application.Common

open System.Collections.Generic
open Pole.Features.Quotas.Contracts
open Pole.Features.Quotas.Primitives

type PostgresQuotaInput =
    { RequestedCpuMillisPerInstance: int64
      RequestedMemoryMiPerInstance: int64
      StorageGbPerInstance: int64
      Instances: int64
      /// Deleted: it uses only its volumes until the erasure.
      IsStopped: bool }

[<RequireQualifiedAccess>]
module PostgresQuotaInput =
    /// Every instance has its own data volume, which also holds the WAL.
    let create requestedCpuMillis requestedMemoryMi storageGb instances =
        if requestedCpuMillis < 1L then
            invalidArg (nameof requestedCpuMillis) "Requested CPU must be positive."

        if requestedMemoryMi < 1L then
            invalidArg (nameof requestedMemoryMi) "Requested memory must be positive."

        if storageGb < 1L then
            invalidArg (nameof storageGb) "Storage must be positive."

        if instances < 1L then
            invalidArg (nameof instances) "Instances must be positive."

        { RequestedCpuMillisPerInstance = requestedCpuMillis
          RequestedMemoryMiPerInstance = requestedMemoryMi
          StorageGbPerInstance = storageGb
          Instances = instances
          IsStopped = false }

    /// A deleted cluster uses only its volumes until the erasure.
    let stopped (running: PostgresQuotaInput) =
        { running with
            RequestedCpuMillisPerInstance = 0L
            RequestedMemoryMiPerInstance = 0L
            IsStopped = true }

    let stoppedStorage storageGb instances = create 1L 1L storageGb instances |> stopped

type PostgresClusterCountQuota() =
    inherit Quota<PostgresQuotaInput>()

    static member QuotaKey = QuotaKey("PostgresClusterCount")

    override _.Key = PostgresClusterCountQuota.QuotaKey
    override _.Unit = "clusters"
    override _.Calculate _ = 1L

type PostgresQuotaProfile
    (
        cpuQuota: CpuQuota,
        ramQuota: RamQuota,
        workloadInstancesQuota: WorkloadInstancesQuota,
        storageQuota: StorageQuota,
        clusterCountQuota: PostgresClusterCountQuota
    ) =
    inherit QuotaProfile<PostgresQuotaInput>()

    override _.Keys =
        [| CpuQuota.QuotaKey
           RamQuota.QuotaKey
           WorkloadInstancesQuota.QuotaKey
           StorageQuota.QuotaKey
           PostgresClusterCountQuota.QuotaKey |]
        :> IReadOnlyCollection<QuotaKey>

    override _.Calculate(input) =
        let storage = storageQuota.Measure(StorageQuotaInput(input.StorageGbPerInstance, input.Instances))

        if input.IsStopped then
            QuotaDelta.Create [| storage |]
        else
            let workload =
                WorkloadQuotaInput(
                    input.RequestedCpuMillisPerInstance,
                    input.RequestedMemoryMiPerInstance,
                    input.Instances
                )

            QuotaDelta.Create(
                [| cpuQuota.Measure(workload)
                   ramQuota.Measure(workload)
                   workloadInstancesQuota.Measure(workload)
                   storage
                   clusterCountQuota.Measure(input) |]
            )

[<RequireQualifiedAccess>]
module PostgresQuotaResourceKey =
    let create clusterId =
        QuotaResourceKey.Create("postgres-cluster", clusterId)
