# Pole Kubernetes lab

The lab is reusable infrastructure for Pole's Kubernetes and end-to-end tests. Tests never create,
replace, or delete its clusters, operators, ingress controller, storage class, Harbor, or BuildKit.
They create isolated namespaces inside it and clean those namespaces after each run.

## Quick start

Start Docker, or start the rootless Podman API socket, then run from the repository root:

```bash
./infrastructure/kubernetes-lab/lab.sh up
./infrastructure/kubernetes-lab/lab.sh verify
dotnet test
```

No test environment variables are required. Tests discover the primary worktree's shared
`.tmp/kubernetes-lab/state.json` and select target `default`. `POLE_K8S_LAB_STATE` and
`POLE_K8S_LAB_TARGET` are optional overrides.

The state also records the selected Docker-compatible endpoint. Container-bearing test assemblies
apply it and the Aspire runtime before Testcontainers or Aspire starts, keeping the separate
`dotnet test` command argument-free with rootless Podman as well as Docker. Explicit Docker,
Testcontainers, and Aspire variables remain overrides.

The default `full` profile contains:

- a topology-capable `default` cluster with cert-manager, CloudNativePG with the Barman Cloud plugin, SeaweedFS Community operator, Harbor,
  and BuildKit;
- `workload-a` and `workload-b` clusters for multi-target tests;
- a shared local registry and pinned k3d, kubectl, Helm, and buildctl clients.

BuildKit runs as a privileged pod inside the disposable lab cluster. This avoids unsupported nested
user-namespace creation under rootless Podman; it does not grant privileges on a production or
user-supplied cluster because the lab never installs into one.

The lab selects an active Podman socket first and otherwise uses Docker. Override auto-detection
with `POLE_K8S_LAB_RUNTIME=podman` or `POLE_K8S_LAB_RUNTIME=docker`. Podman's cgroup-v2 delegation
checks and rootless k3s flags are applied only to rootless Podman. If a Docker-compatible CLI is
connected to the local Podman socket, the lab records the actual daemon as Podman and propagates
that socket to k3d, Testcontainers, and Aspire.

Frontend verification remains separate:

```bash
npm test --prefix src/api/frontend
npm run build --prefix src/api/frontend
```

The E2E fixture starts Playwright in a disposable pinned container. The frontend still needs its
Node dependencies, so run `npm ci --prefix src/api/frontend` once after checkout.

## Ownership and parallel runs

Every test namespace has these labels:

```text
vpole.cloud/owned-by=pole-tests
test.vpole.cloud/worktree-id=<stable worktree id>
test.vpole.cloud/test-run-id=<test-host run id>
```

Names also begin with `pole-<worktree-id>-`. Ordinary teardown deletes only the exact namespace it
created, after verifying its UID and ownership labels. Linked worktrees resolve the same state and
lifecycle lock beneath the primary worktree, while deriving their own IDs from their own Git
metadata. This lets independent worktrees share one lab safely. Lab lifecycle commands (`up`,
`stop`, `reset`, and `down`) are serialized by that shared lock.

Use the recovery command only after stopping tests in the current worktree:

```bash
./infrastructure/kubernetes-lab/lab.sh clean-tests
```

It deletes namespaces and disposable containers carrying the current worktree's exact ownership
selector, waits for volumes to be reclaimed, and then runs the leak audit. `audit-tests` is
read-only and fails when it finds owned namespaces, matching persistent volumes, or labeled test
containers:

```bash
./infrastructure/kubernetes-lab/lab.sh audit-tests
```

`audit-containers` does the last of these checks without a lab.

A full CI run audits every backend job, also after a failed or cancelled test step: jobs with a lab use
`audit-tests` and the others `audit-containers`. GitHub-hosted runners are ephemeral,
so CI intentionally does not call `lab.sh down`.

## Focused profiles

Smaller profiles remain available for focused local work:

| Profile    | Clusters                                                         | Purpose                           |
| ---------- | ---------------------------------------------------------------- | --------------------------------- |
| `minimal`  | `pole-lab-minimal`                                               | One small cluster.                |
| `multi`    | `pole-lab-default`, `pole-lab-workload-a`, `pole-lab-workload-b` | Multi-target behavior.            |
| `topology` | `pole-lab-topology` with three agents                            | Scheduling and topology behavior. |

Focused profiles accept repeated `--overlay` values for `cert-manager`, `cnpg`, and `seaweedfs`.
Harbor and BuildKit are coupled shared services and belong only to the fixed `full` profile, which
accepts no overlay flags.

```bash
./infrastructure/kubernetes-lab/lab.sh up minimal --overlay cnpg
./infrastructure/kubernetes-lab/lab.sh reset multi --overlay cert-manager
```

When both `cnpg` and `cert-manager` are selected, `up` also installs the pinned Barman Cloud plugin
in the CNPG operator namespace. Re-run `up` to apply this addition to an existing lab.

Run the backup/recovery acceptance scenario against that lab:

```bash
bash infrastructure/kubernetes-lab/acceptance/backup-recovery.sh
```

The scenario creates its own namespace and S3-compatible RustFS pod, signs S3 requests from the host
through a loopback port forward, and takes two physical backups. It verifies that the workload can
back up with the host route down and that the host can still read the catalog when a NetworkPolicy
isolates workload access to S3. After deleting the source cluster and its administrator Secret it lists
the two copies, restores the older one by ID and restores the other test cluster to an intermediate
timestamp. Each restore uses a fresh password and checks the recovered rows over TCP. Teardown checks
the namespace UID and ownership labels before deletion. The script requires curl with AWS SigV4 support,
Python 3, OpenSSL, jq, and the same runtime and tooling as `lab.sh`.

The E2E backup scenario connects to its storage through the address of the cluster node, from the pods and from the host.
Docker on Linux gives the host a route to this address. Rootless Podman does not, so this scenario needs a lab with
Docker on Linux, as in CI.

Plain `dotnet test` expects the full profile. Use project or trait filters when deliberately working
with a smaller profile.

## Commands and safety

```bash
./infrastructure/kubernetes-lab/lab.sh status
./infrastructure/kubernetes-lab/lab.sh verify
./infrastructure/kubernetes-lab/lab.sh stop
./infrastructure/kubernetes-lab/lab.sh reset
./infrastructure/kubernetes-lab/lab.sh down
```

The full lab holds several gigabytes of memory even when idle, and only the `full` gate profile and
Kubernetes-backed tests need it. `stop` frees that memory and keeps the clusters, the registry and their
data; `up` starts them again. All worktrees share the lab, so `stop` refuses while any worktree has a
test namespace. Tests that have not created a namespace yet are invisible to it: ask the other active
sessions first. `stop --force` skips the check, for leftovers of a crashed run.

Generated state, standalone kubeconfigs, local credentials, and downloaded tools stay beneath
`.tmp/kubernetes-lab/`. The lab never updates the default kubeconfig or switches its current
context. Cleanup validates the recorded lab-instance labels on the network and every cluster
container, the registry's immutable container ID, and the context and path contract
before deleting lab infrastructure.

Harbor credentials are generated locally in a mode-`0600` ignored file and are referenced by path
from state; secrets are never written into `state.json`. Harbor is HTTP-only and reachable solely
through the lab's loopback mapping from the host. The test-only `harbor.pole.localhost` name maps
to loopback on the host and to the default server inside owned lab nodes and pods. For pod DNS,
`lab.sh up` manages the `pole-lab-harbor.server` entry in the K3s `coredns-custom` ConfigMap.

For rootless Podman, the user service must delegate `cpu`, `cpuset`, `io`, `memory`, and `pids` on
cgroup v2. If the lab reports a missing `cpuset` controller, stop an active
`xdg-document-portal.service` if it owns that controller, configure `user@.service` delegation when
needed, and begin a new user session before retrying. The full multi-node lab also requires
`fs.inotify.max_user_instances` of at least `512`; the script reports the exact one-time `sysctl`
command when the host default is too small. A nonstandard local Podman Unix socket can be selected
with matching `POLE_K8S_LAB_DOCKER_HOST` and `POLE_K8S_LAB_DOCKER_SOCK` values.

## Recovering after a reboot

Run `lab.sh status` to distinguish running, stopped, partially running, and missing lab resources.
Run `lab.sh up` to resume stopped existing resources after validating their recorded ownership.
It resumes the recorded registry and named lab clusters without resetting them. A missing recorded
registry remains an explicit error; normal provisioning creates any absent profile clusters. Follow with `lab.sh verify` before running tests.

With Podman, `up` gives the registry and the cluster nodes fixed addresses at the end of the lab network, because
K3s nodes keep restarting when their address changes. The first `up` that resumes a stopped cluster starts it
twice to record these addresses. If that run is interrupted and nodes keep restarting, run `lab.sh stop` and
then `lab.sh up`.

Rootless Podman containers may remain stopped after reboot even when its API socket is active.
A temporary inotify adjustment also resets at reboot. To persist the required capacity, have an
administrator create `/etc/sysctl.d/90-pole-kubernetes-lab.conf` containing:

```text
fs.inotify.max_user_instances=1024
```

Apply that specific file with `sudo sysctl -p /etc/sysctl.d/90-pole-kubernetes-lab.conf`.
The lab reports insufficient capacity before starting containers.

Infrastructure-free recovery regression tests:

```bash
bash infrastructure/kubernetes-lab/tests/recovery.sh
bash infrastructure/kubernetes-lab/tests/harbor-dns.sh
bash infrastructure/kubernetes-lab/tests/stop.sh
bash infrastructure/kubernetes-lab/tests/verification-port-forward.sh
```

BuildKit verification lets kubectl bind an OS-assigned loopback port and reads its bounded readiness output.
It never reserves a free port before starting the forward; cleanup stops only the recorded child PID.
The port-forward regression covers readiness, failure, timeout and cleanup without calling a cluster.

The lifecycle lock stays in the lab shell. Container-runtime and k3d subprocesses
close its descriptor before launch so long-lived Podman networking/monitor daemons
cannot retain the lock after `up` exits. `tests/lifecycle-lock.sh` checks both runtime
boundaries and confirms that the parent remains locked until it closes the descriptor.

Harbor uses ephemeral storage in this disposable lab. The registry blob-descriptor
cache therefore uses `inmemory`, scoped to the registry process. A Redis cache can
survive replacement of a registry pod whose `/storage` is an `emptyDir`: it then
claims an old manifest exists, skips rewriting its content, and produces
`404 MANIFEST_UNKNOWN` immediately after a successful manifest PUT (see Distribution’s
[descriptor lookup before write](https://github.com/distribution/distribution/blob/v2.8.3/registry/storage/blobstore.go)). The override
is applied on every `up`, including existing generated values. The unchanged
BuildKit scratch-image push/pull verification exercises the affected path; Redis
data is not flushed as a recovery shortcut.

## SeaweedFS Community

The `seaweedfs` overlay installs the official operator chart `0.1.47` (operator `1.0.44`).
The chart archive is verified against the checked-in upstream Helm index SHA-256 before Helm
runs. The full profile installs it on the default target and requires the current six-overlay contract.
Focused profiles select it explicitly:

```bash
./infrastructure/kubernetes-lab/lab.sh up minimal --overlay seaweedfs
bash infrastructure/kubernetes-lab/tests/seaweedfs-overlay.sh
```

A full lab created before SeaweedFS joined this contract is rejected: `up` reports different
overlays, and `status`, `verify`, `audit-tests` and `clean-tests` report an overlay-contract error.
Both name `./infrastructure/kubernetes-lab/lab.sh reset full`, which replaces it: teardown accepts
the earlier overlay set but still requires the recorded ownership labels.

The overlay provides the controller and CRDs. Workload data is created only by a feature or an
acceptance fixture. It does not provision shared object-storage credentials or buckets.

The separate acceptance runner creates its own randomly named cluster, network, loopback API
port, kubeconfig, namespace, and credentials. It does not read or change shared lab `state.json`,
reset shared services, or stop shared nodes. Its three-node mode uses three independent worker
nodes plus a dedicated tainted control-plane node, so an abrupt worker loss leaves the API server
available. Run modes sequentially after coordinating host capacity:

```bash
bash infrastructure/kubernetes-lab/tests/seaweedfs.sh 1
bash infrastructure/kubernetes-lab/tests/seaweedfs.sh 3
```

Both modes exercise real S3 content, bucket-scoped access, in-place rotation of a complete
externally owned credential Secret, revocation of its old key, and bucket retirement enforced
against both the managed identity and an additional ordinary identity while a sibling bucket
remains readable. Three-node mode additionally installs the pinned CloudNativePG controller,
uses a synchronous three-instance metadata database with required durability and failover
quorum, verifies node separation and physical two-copy volume placement, abruptly stops only
its own metadata-primary worker, checks pre-loss content and new writes through a surviving
gateway, and waits for scheduled repair to restore redundancy before restarting that worker.
Missing or failed HA assertions fail the command; S3 success alone is not HA evidence.

The runner requires the lab tools, Python 3, jq, OpenSSL, and curl with AWS SigV4 support.
Temporary state and redacted diagnostics remain under `.tmp/kubernetes-lab/seaweedfs-<run>/`;
credential files are removed at exit. Cluster teardown first verifies the exact lab-instance
ownership labels. See the [SeaweedFS operator contract](seaweedfs.md) for the production shape,
metadata prerequisites, storage accounting, and administrative trust boundary.

For an additional existing-metadata provider scenario, set `POLE_SEAWEEDFS_POST_HA_HOOK` to an
absolute executable local script while running three-node acceptance. The hook runs only after
HA and S3 assertions pass. It receives explicit `POLE_SEAWEEDFS_TEST_KUBECONFIG`, `CONTEXT`,
`KUBECTL`, `NAMESPACE`, `METADATA_CLUSTER`, `NATIVE_CLUSTER`, and `WORK` variables (each prefixed
with `POLE_SEAWEEDFS_TEST_`). It must use these isolated resources and its own owned objects.
Hook failure still triggers the runner's exact cluster cleanup; this option does not leave a
cluster running or allow access to shared lab state.
