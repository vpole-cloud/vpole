# Function revision lifecycle

A Function App is the stable tenant-owned identity and route. A Function revision is an immutable
snapshot of image, configuration, resources, scaling, and handlers. Updates create and validate a
new revision before the active route changes.

## App and revision state

`FunctionApp` keeps two optional revision pointers:

- `ActiveRevisionId` is the revision currently serving new HTTP and timer traffic;
- `PendingRevisionId` is the revision being provisioned and validated.

App status summarizes the user-visible operation (`Provisioning`, `Ready`, `Updating`,
`Suspended`, `Failed`, or `Deleting`). Detailed revision state uses a polymorphic
`FunctionRevisionStatus` hierarchy:

| Status         | Required data                    | Meaning                                                   |
| -------------- | -------------------------------- | --------------------------------------------------------- |
| `provisioning` | optional failed checks           | Kubernetes and Agent contract are not yet validated       |
| `ready`        | `readyAtUtc`                     | Agent metadata is valid; revision may be promoted         |
| `active`       | `readyAtUtc`                     | New traffic is pinned to this revision                    |
| `draining`     | `readyAtUtc`, `drainingSinceUtc` | No new traffic is assigned; durable work may still finish |
| `retired`      | `readyAtUtc`                     | Revision is at zero and has no durable work               |
| `failed`       | failure code, message and reason | Provisioning or pre-promotion validation failed           |

The explicit hierarchy prevents invalid combinations such as a provisioning revision with a ready
timestamp or a failed revision without failure details. API JSON uses the `type` discriminator on
the nested `status` value; `FunctionRevisionDto` itself is not polymorphic.

## Valid transitions

```mermaid
stateDiagram-v2
    [*] --> Provisioning
    Provisioning --> Ready: Agent contract validated
    Provisioning --> Failed: provisioning failed
    Ready --> Active: promotion transaction
    Ready --> Failed: pre-promotion failure
    Active --> Draining: replaced by promoted revision
    Draining --> Retired: zero replicas and no durable work
    Retired --> [*]
    Failed --> [*]
```

Transition methods reject an invalid source status with an exception because such a call is an
internal invariant violation. Application services return `Result` for expected outcomes such as a
missing app, a concurrent update, or an ineligible promotion.

## Create and provision

Creating an app runs one Mongo transaction that:

1. reserves the normalized Function route;
2. stores the app with revision 1 as `PendingRevisionId`;
3. stores revision 1 as `provisioning`;
4. admits the peak revision quota;
5. writes app-created and revision-created events to the outbox.

The revision starts when the current generation of its `ResourceDeployment` is applied. The revision
and that generation are saved in one transaction, so the order of their events does not matter: if the
revision-created event arrives first, the consumer defers the revision, and the applied event starts it.
A periodic verification of an applied generation does not delay the start. The revision becomes `failed`
when waiting cannot help: `placement-mismatch` when the deployment is missing or belongs to another
placement, and `resource-deployment` when the deployment failed and cannot be retried.

The revision-created consumer is idempotent. It creates or replaces the revision Deployment and
Service without overwriting an existing replica count or newer scale-generation annotation.
Deployments begin at zero replicas.

The provisioner then:

1. asks the revision coordinator to activate `minInstances`, but at least one instance;
2. waits for a ready Pod from the local EndpointSlice snapshot;
3. calls Agent metadata with a bounded timeout;
4. verifies protocol version, app/revision/Pod identity, accepting lifecycle state, complete handler
   set, trigger kinds, and handler concurrency;
5. persists `ready` with `readyAtUtc`;
6. promotes the revision.

The start has no other scale write. The created and the applied event can be handled at the same time, so the
revision may already be active and running requests when a late handler has checked the Agent. After the promotion
only the [scaler](runtime-architecture.md#scaling-and-scale-to-zero) lowers the instance count, after closing
admissions, and it restores `minInstances` if there are fewer. So with `minInstances: 0` a new revision keeps its
first pod until it has been idle for `scaleDownDelaySeconds`. A handler that is late in the activation itself can
wake an idle revision once more. The scaler stops that pod like any other idle one, but it can do so before
`scaleDownDelaySeconds` has passed again, because the revision was already idle.

`ready` is a durable boundary rather than a transient local flag. If the consumer is redelivered
after readiness was stored, provisioning resumes at promotion instead of repeating metadata
validation as though the revision were new.

If provisioning fails, Pole first stores `failed` and updates the app, and only then scales the revision to zero.
The created and the applied event can be handled at the same time, so the failure is stored only while the revision
still has the status that the handler knew: `provisioning`, or `ready` when the promotion failed. A handler whose
error is outdated leaves a ready or active revision alone. It scales to zero only a revision that is stored as
`failed`, because it may have scaled that revision up after another handler failed it.

A failed revision is never routable. If Pole stops between the two steps, or Kubernetes refuses the scale, the
revision keeps its pods until the [cleanup of finished revisions](#draining-and-retirement) deletes its Deployment:
about five minutes, or longer while the app's `ResourceDeployment` is not applied.
A permanent failure of the resource deployment, or a placement mismatch, only stores `failed`: Pole does not
scale that revision down, because the deployment gives it no valid placement to act on.

### Why no instance became ready

When the activation timeout ends, Pole reads the pods of the revision once, for at most one second, and keeps what
Kubernetes says as the `reason` of the failure. This happens before the revision is stopped, because its pods are gone
after that. A timer run that could not start the function has the same `reason` in its `error`.

Only the reasons below are published, in the words of Kubernetes. If the pods give several of them, the first one in this
order is kept: a problem that somebody must fix goes before one that may pass by itself.

| Reason                                                 | Meaning                                                                |
| ------------------------------------------------------ | ---------------------------------------------------------------------- |
| `ImageRunsAsRoot`, `ImageUserNotNumeric`               | The user of the image is root, or Kubernetes cannot tell               |
| `InvalidImageName`, `ErrImagePull`, `ImagePullBackOff` | The image could not be pulled                                          |
| `CreateContainerConfigError`                           | The settings of the container are not complete                         |
| `CreateContainerError`, `RunContainerError`            | The container could not be created or started                          |
| `OOMKilled`                                            | The container was stopped at its memory limit                          |
| `CrashLoopBackOff`, `Error`, `Completed`               | The container stopped before it was ready                              |
| `Unschedulable`                                        | No node had room for the pod                                           |
| `WaitingForNetworkPolicy`                              | Pole's init container still held the pod, whatever kept it from ending |
| `ContainerCreating`, `PodInitializing`                 | The image was still loading, or the container was not created yet      |

Otherwise `reason` is `null`: Kubernetes gave another reason or none, there is no pod, or the cluster did not answer. It
is also `null` when a pod is ready and only its address did not reach Pole. A problem of the cluster is therefore never
shown as a fault of the function. A container that runs but does not
answer has no reason either, until its startup probe stops it after about 60 seconds.

`reason` only explains a failure and never changes the result. Messages of Kubernetes and names of pods and nodes are not
published. The container of a function can choose the code and the message of a failed run, but not the reason. The public
gateway answers its callers with a fixed text, because anybody can call it.

### Temporary errors

A temporary error while Pole applies or scales the revision does not fail it.
`FunctionRevisionKubernetesFailures` decides which errors are temporary:

| Temporary                                                                    | Final                                 |
| ---------------------------------------------------------------------------- | ------------------------------------- |
| No connection, no answer in time, unusable answer                            | HTTP 400, 403, 422, any other status  |
| HTTP 401, 404, 408, 429, 5xx, and 409 after the normal conflict handling     | Network baseline of another placement |
| Target or its NetworkPolicy enforcement, or the network baseline unavailable | Invalid replica count                 |
| Function gateway source missing, Secret projections not ready                | Unexpected exceptions                 |

The consumer first handles the same event again after 2, 10 and 30 seconds, only for these errors. If the last
attempt fails too, the revision stays `provisioning` and stores one failed check in `startFailures`: how many checks failed in a
row, when the last one failed and why. The app's active revision keeps serving. The deployment stays applied, so
its periodic verification sends another applied event about every five minutes, and that event starts the next
check. It resumes only the app's current pending revision at its current applied deployment generation. Deleting
apps and stale applied events do not restart provisioning.

The third failed check in a row, usually 11 to 13 minutes after the first error, fails the revision with
`start-retries-exhausted`, because the app accepts no other update while a revision is pending. The created and the
applied event of one start can fail together, so failures less than two minutes apart count once. A failed check is
stored only while the revision is still pending, `provisioning` and has the count that the handler read: a late
handler cannot fail or stop a revision that another one started.

The stored reason has only Pole's own text and the HTTP status, never a server answer or an exception message.
While the deployment itself fails and is retried, it sends no applied event: the revision waits for it without a
limit, and the deployment shows the error.

## Promotion

Promotion is a Mongo transaction and is safe to retry:

- the candidate must still be the app's pending revision and have `ready` status;
- the candidate becomes `active`;
- the previous active revision, if any, becomes `draining` and stores the moment in `drainingSinceUtc`;
- `ActiveRevisionId` switches to the candidate and `PendingRevisionId` becomes null;
- the route binding switches to the new immutable revision and handler routes;
- timer states are reconciled to the new revision and removed triggers are disabled;
- temporary rollout peak quota is replaced by the promoted revision's allocation;
- a revision-promoted event is written to the outbox.

Conditional filters include tenant, app, revision, pointer, and status values. If another operation
wins the race, the service re-reads state and returns success only when the requested result is
already present; otherwise it returns a conflict. This makes outbox redelivery idempotent without
allowing a stale promotion to overwrite a newer revision.

HTTP route resolution and timer reconciliation read the active revision pointer, so new work cannot
be split between revision specs during the transaction.

The previous revision keeps serving until this transaction, also while the app is `Updating` and its
deployment applies the new generation. It stops when the deployment has failed, except when the only reason is that
[the cluster does not answer](runtime-architecture.md#when-the-cluster-does-not-answer). Each automatic retry of a
failed deployment is an ordinary attempt, so the active revision serves again during it.

## Draining and retirement

The scaler treats the active revision as serving and the previous revision as non-serving. A
draining revision receives no new HTTP admissions or newly reconciled timer schedule, but already
materialized durable invocations remain pinned to their original revision.

The scaler quiesces and scales a draining revision to zero as soon as its pods report no work and its last call ended
`scaleDownDelaySeconds` ago. The quota counts only the new revision, so this wait has an end: after the
[drain limit](runtime-architecture.md#drain-limit-of-a-replaced-revision), at most 5 minutes with the default
settings, the pods are not asked any more. Then only requests before their start and timer runs keep the revision,
and 24 hours after the replacement it starts no more timer attempts.

Several old revisions can drain side by side: an app can have as many as it had updates within the limit. Until
they stop, a tenant can exceed its quota by one old revision per app and update.

Retirement is allowed only when:

- Kubernetes has converged to zero ready/available replicas; and
- no invocation for the revision is pending, dispatching, running, or retry-scheduled.

Only then does `draining` become `retired`. This prevents a rollout from deleting the execution
target of already durable timer work.

A `retired` or `failed` revision never runs again, so only its stored record stays. Each apply and each
periodic verification of the app's `ResourceDeployment` deletes the Deployments and Services of such
revisions, usually within about five minutes. It deletes only objects with the complete identity labels of
the app and one of these revisions. If a deletion fails, Pole logs it and the next run repeats it; the
active revision keeps serving. A deployment that failed permanently is not applied again, so its cleanup
waits for the next update of the app.

## Deletion

Deleting an app marks its desired state and status as `Deleting`, disables its route binding, and
writes a deletion-requested event in one transaction. This immediately stops new route resolution,
and repeated delete requests are idempotent.

The app's `ResourceDeployment` is deleted with it: the reconciler removes the Services and Deployments of
every revision and closes the gateway's access to the app. After that a consumer deletes the stored
documents of the app, including its revisions, route binding, timers, invocations and usage.

## Persistence representation and migration

MongoDB stores revision status as a discriminated subdocument. The application configures known
derived types for both BSON and JSON, and indexes active revision state with subtype-aware filters.

`FunctionRevisionStatusMigration` converts the earlier enum/nullable-field representation to the
polymorphic `Status` document and rebuilds affected indexes. The migration is intentionally kept in
the feature application project because it owns the durable Function schema.

## Related runtime guarantees

Lifecycle state alone does not coordinate live traffic. The [runtime architecture](runtime-architecture.md)
explains distributed admission leases, activation single-flight, scaler ownership, quiescing,
generation fencing, endpoint discovery, and durable timer delivery.
