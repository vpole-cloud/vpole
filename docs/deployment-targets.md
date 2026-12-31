# Deployment targets

One installation of vPole manages one Kubernetes cluster. Its connection is a platform-owned `DeploymentTarget` record. The target is not tenant data. Tenants see only whether it accepts new workloads, never its connection; see the [feature README](../src/features/DeploymentTargets/README.md#api-and-tenant-boundary).

The cluster can be the one that vPole runs in or a remote one. To run workloads in another region, install vPole there as well. The database refuses a second target: a unique index on a field that no target has lets the collection hold one document. An installation that already has two targets does not start with this version and says why. There is no conversion.

## Model and state

Each target has a stable ID, display name, stable cluster identity, connection version, configuration revision, health and capability observations, `Enabled`, and `AcceptsWorkloads`.

- `Enabled = false` prevents Pole from creating a client for the target. Existing reconciliation reports the connection as unavailable.
- `AcceptsWorkloads = false` rejects new workload admission but does not prevent a client from being used to reconcile workloads already assigned to the target.
- Health is observational. A degraded observation does not become an admission latch; explicit `Enabled` and `AcceptsWorkloads` state controls admission.
- Validation observations are compare-and-set against both target revision and connection version. They do not increment the configuration revision.
- Credential rotation increments both the target revision and connection version and must resolve to the same stable cluster identity. Changing credentials cannot retarget an existing target ID.

The stable identity is derived from the `kube-system` namespace UID. Validation also records the Kubernetes server version and self-subject access results for get/create/update/patch/delete on namespaces and NetworkPolicies, list on NetworkPolicies, and create/patch on ServiceAccounts.

The only target is also the default one, stored in the singleton `DeploymentTargetSettings` document. RuntimeCell placement persists the target for each isolation scope, and ResourceDeployment persists it for each adopted workload. No API changes the default. Tenant requests and manifests do not name a target, and a refusal to admit a new workload or domain zone does not name it either.

## Pause of new applications

New applications are paused when a platform administrator turns them off or disables the target, when the target is being deleted, or when the [NetworkPolicy evidence](#networkpolicy-enforcement-readiness) is missing. Requests are refused with `409 deployment-targets.new-workloads-unavailable`. The answer is the same for every cause and does not name it; platform administrators see the cause on the target. A public web service or a domain zone on a cluster without public ingress gets `422 deployment-targets.public-ingress-unavailable`; during a pause the pause is the answer.

| Refused during a pause                       | Continues                                                                   |
| -------------------------------------------- | --------------------------------------------------------------------------- |
| A new resource, through the API or from Git  | Changes and deletion of existing resources, through the API or from Git     |
| A restore, because it creates a new database | Existing backup policies and a first backup                                 |
| A new domain zone                            | A custom hostname in an existing zone, for a service that is already public |
| A private web service that becomes public    | More replicas or another size of an existing resource                       |

Accepting a change is not the same as applying it. While the target is disabled or its isolation is not proven, the reconcilers do not open traffic or start a changed workload there. The accepted change waits and is applied after the cause is gone. A first backup is refused when the target is disabled or being deleted, because it needs the cluster at once.

## Connection kinds and security

Supported connection kinds are:

- `InCluster`: stores only the kind and version. Kubernetes supplies the mounted service-account identity at runtime.
- `Kubeconfig`: accepts one explicit context and persists a canonical, self-contained credential encrypted with the shared envelope-encryption service.
- `ServiceAccount`: accepts an HTTPS API server, embedded CA, and token. The encrypted authenticated payload includes the server, CA, and token; duplicated metadata is compared after decryption so database tampering cannot redirect a valid bearer token.

Imported kubeconfigs are treated as untrusted input. Pole rejects exec and auth-provider plugins, file references, basic authentication, impersonation, insecure TLS, HTTP API servers, incomplete credentials, and ambiguous mixed credentials. Remote clients trust only the embedded CA (PEM bundles and base64 DER are supported), verify the API-server hostname against SAN entries, require the server-authentication EKU, disable redirects and proxy use, and use bounded connect and request timeouts. They do not fall back to the host trust store or download certificate material.

API responses expose only connection kind and version. Plaintext credentials, encrypted envelopes, wrapped keys, and certificate material are not returned or logged. Remote credentials use platform-scoped associated data containing the target ID, value name, and connection version. Rewrapping is available through the bounded, optimistic-CAS platform endpoint:

`POST /api/v1/platform/encryption/deployment-target-credentials/rewrap`

## Bootstrap

After envelope-encryption initialization and database migrations, startup runs an idempotent first-target bootstrap before hosted reconcilers start.

1. If a valid default already exists, startup does nothing.
2. If a target exists but settings are missing, startup makes that target the default.
3. If the registry is empty, Pole prepares and validates one `Local cluster` connection.
4. Target and default settings are inserted in one MongoDB transaction. The unique indexes on targets and settings make concurrent replicas, or a replica and an administrator who connects a cluster at the same moment, converge on one result.
5. After that transaction, MongoDB is the source of truth. Startup configuration is not consulted to replace or rotate the stored connection.

`DeploymentTargets:Bootstrap:Mode` supports `Auto`, `InCluster`, and `Kubeconfig`. `Auto` selects `Kubeconfig` in Development and `InCluster` in every other environment. Development can set an absolute `KubeconfigPath` and optional `KubeconfigContext`; otherwise Pole reads one absolute `KUBECONFIG` file or the standard user kubeconfig. Merged `KUBECONFIG` lists are rejected so the imported credential is deterministic.

Bootstrap network sources are explicit under `DeploymentTargets:Bootstrap:WorkloadConfiguration:NetworkSources`.
`Pods` maps each provider-owned source name (for example, `public-ingress`,
`functions/gateway`, `seaweedfs/operator`, `postgres/operator`, or `telemetry/collector`) to a required namespace and nonempty pod-label map.
`Cidrs` maps source names to a canonical
IPv4 or IPv6 CIDR; validation rejects the unrestricted `/0` prefix, and the administrator
must limit the range to the required CNI-visible source addresses. A purpose may occur in
only one map. Invalid names, labels, CIDRs, and duplicate names fail
startup. Empty maps configure no source. For example:

```json
{
    "DeploymentTargets": {
        "Bootstrap": {
            "TechnicalName": "local",
            "WorkloadConfiguration": {
                "NetworkSources": {
                    "Pods": {
                        "public-ingress": {
                            "Namespace": "kube-system",
                            "PodLabels": {
                                "app.kubernetes.io/name": "traefik",
                                "app.kubernetes.io/instance": "traefik-kube-system"
                            }
                        }
                    },
                    "Cidrs": {}
                }
            }
        }
    }
}
```

The platform target create/update API uses a `networkSources.entries` object keyed by source
name. Each source has a JSON `kind` discriminator: `Pod` with `namespace` and `podLabels`,
or `Cidr` with `cidr`. Pod namespace and labels form one conjunctive Kubernetes policy peer;
they are not alternate identities. CIDR sources identify addresses visible to the CNI, which
may differ from the original sender after NAT. Configure only the addresses actually required
by the cluster's routing path. The [answer for tenants](../src/features/DeploymentTargets/README.md#api-and-tenant-boundary) reports readiness,
not these platform source identities.

### Telemetry collector

The network source `telemetry/collector` names the pods that scrape metrics, which are the agent of the
[collector chart](../infrastructure/telemetry-collector/README.md):

```json
{
    "telemetry/collector": {
        "Namespace": "vpole-telemetry",
        "PodLabels": {
            "app.kubernetes.io/instance": "vpole-telemetry",
            "app.kubernetes.io/component": "agent"
        }
    }
}
```

vPole then writes one more NetworkPolicy for each deployment with metrics. It opens these TCP ports to that source and
to nobody else:

| Resource    | Ports                                                                                              |
| ----------- | -------------------------------------------------------------------------------------------------- |
| PostgreSQL  | 9187                                                                                               |
| Redis       | 9121                                                                                               |
| SeaweedFS   | 9324 (master), 9325 (volume), 9326 (filer), 9327 (S3 gateway)                                      |
| Web service | The port of its [metrics setting](../src/features/WebServices/README.md#metrics-and-opentelemetry) |
| Function    | None                                                                                               |

With the source and the chart, vPole also runs the [exporter](../infrastructure/telemetry-collector/README.md#exporter), which sends the
data to the destinations of the tenants. It needs attested NetworkPolicy enforcement. The source can also name your
own Prometheus: without the chart in that namespace, vPole only opens the ports.

The policy selects all pods of the deployment, so the four SeaweedFS ports are open on every SeaweedFS pod. The internal
PostgreSQL cluster of a replicated SeaweedFS does not listen on them, and its own metrics port stays closed.

The network destination `telemetry/collector` names the pods that take OTLP, which are the receiver of the same chart:

```json
"telemetry/collector": {
    "Namespace": "vpole-telemetry",
    "PodLabels": {
        "app.kubernetes.io/instance": "vpole-telemetry",
        "app.kubernetes.io/component": "receiver"
    },
    "Ports": [4317, 4318]
}
```

It must be a pod destination, because vPole takes the namespace of the receiver from it. With it:

- Web services and functions get the [variables](../src/features/WebServices/README.md#metrics-and-opentelemetry) that send
  OTLP to the receiver. **Each web service restarts once** when you add, move or remove the destination. A function gets
  them with its next revision, so [redeploy](../src/features/Functions/README.md#redeploy) it.
- The way to these ports opens only for a web service or function with an effective telemetry destination, up to about five
  minutes after it gets one. It closes in the same way.

Without the source, vPole creates no such policy, and deployments work as before. When you add, change or remove the
source, each running deployment follows with its next regular check, after about five minutes. A removed source is
therefore not cut off at once.

### Network destinations

`NetworkDestinations` lists the addresses outside a runtime cell that workloads on this target may reach for the
platform's own needs. Bootstrap uses `DeploymentTargets:Bootstrap:WorkloadConfiguration:NetworkDestinations` with
`Pods` and `Cidrs` maps; the API uses `networkDestinations.entries` with a `Pod` or `Cidr` `kind`. A pod destination
has a namespace, pod labels and ports. A CIDR destination has a list of ranges and ports; a `/0` range is rejected.
Ports are the ones that the destination listens on, not Service ports.

If the destination runs in the cluster, use its Service name and a pod destination where you can. If workloads reach it
through a NodePort, use one CIDR destination that lists the pod range, the node addresses, the pod port and the node
port. On the node whose address is used, the policy sees the pod address; on the other nodes, it sees the node address
and the node port. On Cilium, a CIDR does not match pod or node addresses by default, so such a destination needs its own
Cilium policy.

| Name                        | Used by                                                                                 | When it is missing                                  |
| --------------------------- | --------------------------------------------------------------------------------------- | --------------------------------------------------- |
| `kubernetes-api`            | CloudNativePG inside PostgreSQL and replicated SeaweedFS pods                           | These resources are not applied and report a reason |
| `backup-storage`            | PostgreSQL backups and restores, and [vPole itself](#backup-storage)                    | Backups cannot reach their storage                  |
| `cluster-dns`               | Every workload, in addition to the `kube-dns` pods in `kube-system`                     | Only the `kube-dns` pods are reachable              |
| `telemetry/collector`       | Web services and functions with a [telemetry destination](#telemetry-collector)         | Their OTLP is not collected                         |
| `telemetry-endpoint/<name>` | The [telemetry exporter](../infrastructure/telemetry-collector/README.md#exporter) only | It reaches only public IPv4 addresses               |

A `telemetry-endpoint/` address is open to every tenant: any of them can create a telemetry destination with it. Name only
endpoints that ask for credentials, such as a telemetry server inside the cluster. If the server has a public address that
leads back into the cluster, it needs an entry too when the CNI sees its internal address.

For `kubernetes-api`, list the addresses behind the `kubernetes` Service, not the Service address:

```sh
kubectl get endpointslices --namespace default --selector kubernetes.io/service-name=kubernetes
```

```json
"NetworkDestinations": {
    "Cidrs": {
        "kubernetes-api": { "Cidrs": ["192.0.2.10/32"], "Ports": [6443] }
    }
}
```

On Cilium, a CIDR does not match the address of a cluster node by default, so the API server stays unreachable even when
`kubernetes-api` is set. Add a policy that opens it for PostgreSQL and SeaweedFS pods, with the port on which the API
server listens. Tenants cannot set these labels. `enableDefaultDeny` needs Cilium 1.16 or later. Keep it: without it,
this policy alone would close all other egress of these pods, including DNS and replication, until vPole adds its own
policies:

```yaml
apiVersion: cilium.io/v2
kind: CiliumClusterwideNetworkPolicy
metadata:
    name: vpole-kubernetes-api
spec:
    endpointSelector:
        matchExpressions:
            - key: io.cilium.k8s.namespace.labels.vpole.cloud/tenant-id
              operator: Exists
            - key: vpole.cloud/resource-type
              operator: In
              values: [Postgres, SeaweedFS]
    enableDefaultDeny:
        egress: false
    egress:
        - toEntities: [kube-apiserver]
          toPorts:
              - ports:
                    - port: "6443"
                      protocol: TCP
```

`kubernetes-api` is still required, because vPole checks it. `policyCIDRMatchMode: nodes` is an alternative that vPole
has not been tested with. It also makes public node addresses part of internet access, unless you list them.

vPole does not know the policies that you write against its labels. If a release changes a label key, change these
policies at the same moment as the upgrade. A selector with an old key matches no pods and reports no error, so an allow
policy stops opening traffic and a deny policy stops closing it.

All keys moved to `vpole.cloud/` and `test.vpole.cloud/` without a migration. An installation that ran an earlier version
must remove the namespaces that vPole created and its database before the upgrade. Otherwise vPole treats the existing
policies as foreign objects, and old egress policies stay open.

Every PostgreSQL cluster can reach `kubernetes-api` and `backup-storage`, whether or not it has backups. Tenants are
superusers in their databases and can run programs in these pods, so list only the addresses you need, and make
sure that the storage requires credentials.

Tenants can allow internet access for a web service or Function App. It opens every port of public IPv4 addresses, but
never the CIDRs of any destination listed here. Private, carrier-grade NAT, link-local and other reserved ranges stay
closed too, and so does IPv6.

For web services and functions, vPole also closes the addresses behind the `kubernetes` Service, which are those of the
API server. It reads them again with each regular check of a deployment, so a new address is closed after about five
minutes. The platform identity needs `list` on `endpointslices` (`discovery.k8s.io`) in the namespace `default`. Without
it, the deployment of a web service or function with internet access fails with `KubernetesApiAddressUnavailable`. Its
existing policy stays as it is, so addresses that you list in the meantime are not closed for it either. The
[telemetry exporter](../infrastructure/telemetry-collector/README.md#exporter) closes only the addresses that you list.

vPole does not detect other public addresses of the cluster. If the nodes, the pod or Service network, or other systems
you protect have public addresses, list them under any name, for example `cluster-nodes`: a name that no provider uses
only closes these addresses. This includes a public address of the API server that is not behind the `kubernetes`
Service, for example a load balancer, and each address of several API servers, because one that restarts can be missing
from the Service for a while. A firewall in front of the nodes does not replace this, because traffic from a pod to its
own node never crosses it. A public backup storage address listed here is also closed to tenant applications.

An application that calls a public name of a service in the same cluster may still be blocked, because the cluster can
translate the load balancer address to a private pod address first. For a web service, database or storage of the same
tenant on the same target, declare a resource connection and call the host and port that it returns, not the public name.
Other services in the same cluster may stay unreachable.

Tenants cannot see or change destinations. A tenant may choose the endpoint of a backup destination, but backups reach
it only when the operator lists its address here.

With `DeploymentTargets:Bootstrap:Enabled=false` the server starts without a cluster. Tenants see that new applications are paused until a platform administrator connects the cluster with `POST /api/v1/platform/deployment-targets/`. The [default compute profile](../src/features/ComputeProfiles/README.md) follows shortly after, without a restart.

#### Backup storage

A tenant chooses the endpoint of a backup destination. PostgreSQL pods write the copies there, and vPole reads the list
of copies from the same endpoint, also before a restore. The pods reach only listed addresses, also when the storage is
public. vPole itself connects to:

- public addresses, on every port;
- other addresses only if the CIDR destination `backup-storage` lists the address and the port.

Every tenant can use these addresses as an endpoint. List the narrowest ranges, and make sure that everything that listens
there on these ports asks for credentials. Other network destinations close nothing for vPole itself. If cluster nodes,
pods or the server of vPole have public addresses, use a firewall or an egress policy on the server to close them.

```json
"NetworkDestinations": {
    "Cidrs": {
        "backup-storage": { "Cidrs": ["192.0.2.20/32"], "Ports": [9000] }
    }
}
```

With this example, vPole reads from `http://192.0.2.20:9000`, or from a name with this address. It checks the address of
a name for each connection, also after a redirect.

- **Never allowed.** Loopback, link-local, unspecified and multicast addresses and the well-known NAT64 prefixes stay
  closed even when they are listed. Storage on the same host needs another address of that host.
- **Storage in the cluster.** A pod destination opens the storage only for the PostgreSQL pods, because labels say nothing
  about an address. Use one CIDR destination instead. List the address and port of its Service, which vPole uses if it
  runs in the same cluster, and the pod range and pod port, which the network policy sees. All these addresses are open on
  all listed ports, to every PostgreSQL pod and to vPole itself. On Cilium, a CIDR does not match pods by default, so first
  add your own Cilium policy from the PostgreSQL pods to the storage; without it, backups stop. Before an upgrade from a
  version that read such storage with a pod destination, change the entry in this way.
- **When the address is not listed.** Backups can go on, but the list of copies and restores answer that the storage is
  unavailable. The log of vPole has a warning with the address and the port.
- **Certificates.** For storage with a certificate of a private authority, add the authority to the trust store of the
  image or host that runs vPole. vPole does not read `AWS_CA_BUNDLE`.
- **Proxy.** vPole connects to the storage directly and ignores `HTTP_PROXY` and `HTTPS_PROXY`. If the
  server of vPole reaches the storage only through a proxy, backups work, but vPole cannot list or restore them.

#### Upgrade from a version without egress isolation

vPole adds the new policies to existing runtime cells within minutes after the upgrade. Traffic that uses no declared
connection then stops, including traffic to the internet. Declared connections can also stop briefly until vPole writes
their policies. PostgreSQL and replicated SeaweedFS lose the Kubernetes API until you configure it, so plan an
interruption for them. SeaweedFS data that an earlier version wrote as root can become unreadable on volumes that ignore
`fsGroup`, so back it up first.

1. Allow the platform identity to `list` NetworkPolicies in all namespaces and to `create` and `patch` ServiceAccounts.
   Without the second permission, vPole closes egress but cannot write the policies that open it again.
2. On Cilium, add the policy for the API server from [network destinations](#network-destinations).
3. Upgrade vPole.
4. Right away, set `kubernetes-api` on every target that runs PostgreSQL or replicated SeaweedFS, and `backup-storage`
   where PostgreSQL backups run. Set `cluster-dns` when workloads do not query the `kube-dns` pods in `kube-system`
   directly, for example with NodeLocal DNSCache. Earlier versions do not accept these settings.
5. Validate each target.
6. Wait for the PostgreSQL and SeaweedFS deployments that failed in the meantime: they retry on their own within
   15 minutes. A tenant member with write access can retry one earlier; the platform administrator role cannot.
7. If nodes or other protected systems have public addresses, list them as [destinations](#network-destinations) before
   tenants allow internet access. That section also says which addresses of the API server to list.
8. Tell tenants to set `internetAccess` on the web services and Function Apps that need the internet. In GitOps
   repositories, change the YAML only after the upgrade: earlier versions reject the whole snapshot with this field.
9. Find the pods that [still run without `runAsNonRoot`](workload-placement.md#pod-security), then fix their images or
   delete them. Kubernetes does not stop such a pod when its new version is rejected.

#### Upgrade to a version that closes the API server by itself

Before the upgrade, allow the platform identity to `list` `endpointslices` (`discovery.k8s.io`) in the namespace
`default`. An identity with cluster-admin rights already may. Without this right, the deployment of each web service and
function with internet access fails with `KubernetesApiAddressUnavailable` within about five minutes after the upgrade:

- **Functions stop serving.** Requests get 503 and timers wait, except during the short retries.
- Web services keep running, but new releases of them do not start.

After you add the right, they recover on their own within 15 minutes:

```yaml
apiVersion: rbac.authorization.k8s.io/v1
kind: Role
metadata:
    name: vpole-kubernetes-api-address
    namespace: default
rules:
    - apiGroups: [discovery.k8s.io]
      resources: [endpointslices]
      verbs: [list]
```

Bind the Role to the identity of the platform with a RoleBinding in the same namespace.

#### Upgrade to a version whose pods wait for their network policy

After the upgrade, the pods of all web services and functions restart once. Web services keep serving during this. A
function stops for some seconds, and a request to it that needs more than 30 seconds is cut.

- Nodes load one more image, see [the wait](#the-start-of-a-pod). If they can reach only your own registry, set
  `Kubernetes:NetworkPolicyWait:Image` before the upgrade.
- The start of a function takes longer, about 6 to 9 seconds on K3s. Raise activation timeouts that leave no room for this.
- If policies on your cluster are in effect from the start of a pod, you can confirm that and turn the wait off. This
  restarts the pods once more.

#### Upgrade to a version whose Redis waits for its network policy

After the upgrade, every Redis restarts once, at the next regular check of its deployment. A Redis has one instance, so
its clients cannot reach it until the new pod is ready. The restart needs the image of
[the wait](#the-start-of-a-pod), as above.

A restart normally keeps the data: Redis writes a snapshot to its volume before it ends. Changes since the last snapshot
are lost in these cases:

- A client has turned snapshots off, for example with `CONFIG SET save ""`. Before the upgrade, run `BGSAVE` and wait
  until it has finished; only changes after it are lost then.
- The snapshot fails, for example because the volume is full, or takes longer than 30 seconds. Kubernetes then stops
  Redis without it.

The upgrade does not add these cases. They apply to every restart of a Redis, for example with another compute profile.

An identity without cluster-admin rights now needs the right to `get` and `delete` `pods` in the namespaces of resource
groups. vPole deletes a Redis pod only while an outdated wait holds it, because Kubernetes does not replace such a pod.

- Without `delete`, the deployment of that Redis fails with `KubernetesPodDeletionForbidden`. After you add the right, it
  recovers on its own within 15 minutes.
- Without `get`, vPole does not notice such a pod. It stays not ready with the reason `WaitingForNetworkPolicy` until you
  delete it yourself.

Every other Redis works without this right.

If something in your cluster rewrites the images of pods, for example to use a mirror, every pod held by the wait looks
outdated. vPole then replaces it at each regular check while the wait holds it. Without `delete`, the deployment can fail
with `KubernetesPodDeletionForbidden` during a normal wait; the next attempt after the wait succeeds. To avoid both, set
`Kubernetes:NetworkPolicyWait:Image` to the rewritten name.

## Platform API

All deployment-target endpoints require the platform-admin role:

- `GET /api/v1/platform/deployment-targets/`
- `GET /api/v1/platform/deployment-targets/{id}`
- `POST /api/v1/platform/deployment-targets/`
- `PUT /api/v1/platform/deployment-targets/{id}`
- `PUT /api/v1/platform/deployment-targets/{id}/credentials`
- `PUT /api/v1/platform/deployment-targets/{id}/network-policy`
- `POST /api/v1/platform/deployment-targets/{id}/validate`
- `DELETE /api/v1/platform/deployment-targets/{id}`

Configuration updates and credential rotation are revision-fenced. `POST` connects the cluster when bootstrap is disabled and makes it the default. When a cluster is already connected, `POST` returns `409 deployment-targets.cluster-already-connected`.

The connected cluster cannot be deleted. To move to another cluster, install vPole again. The deletion described below still applies to a target that is not the default one. No current version creates such a target, but an earlier one could leave it in the database.

Deletion is a retryable two-phase operation. Pole first persists `DeletionRequestedAtUtc` and turns off `AcceptsWorkloads`; this durable fence prevents any new workload or durable reference from being admitted. It then performs one indexed lookup in the central `DeploymentTargetReferences` registry and finally deletes the exact fenced version. If a reference still exists, the target remains visible as pending deletion and does not accept new workloads; remove the references and retry the same delete request.

Every feature that persists a deployment-target reference must use the central reference-admission contract:

1. In the same MongoDB transaction that creates its resource placement, call `ApplyDeploymentTargetReferenceChanges` with a stable owner type and owner ID and the added target.
2. In the same transaction that removes the placement, call it with the same owner identity and the removed target.

The admission service writes the target fence and central registry atomically. Those fence writes contend with target deletion on the target document. A registration committed first is visible to the deletion guard; a deletion fence committed first rejects registration. Reference removal can race safely, but may make the current delete attempt return a conflict that is resolved by retrying.

Runtime cells register `OwnerType = "RuntimeCell"` and `OwnerId = RuntimeCell.Id` in the
same transaction that creates the cell and its initial reconciliation event. The reference
remains until namespace deletion succeeds. It is a referential-integrity index used to block
unsafe target deletion; the RuntimeCell document remains the source of truth for placement
and lifecycle. See [workload placement](workload-placement.md).

ComputeProfile target mappings also register references with owner type `compute-profile` in the
same transaction as catalog changes. The reference protects the mapping; the profile remains the
source of truth. An existing mapping cannot change, and it can be removed only while no placement
uses the profile on that target; the same rule applies to StorageProfile mappings. Mapping validation inspects node labels, architecture, extended-resource
allocatable quantities, and RuntimeClass scheduling against the target cluster without treating
temporary cordon/readiness state as permanent capability.

StorageProfile target mappings register references with owner type `storage-profile` in the same way. They need an
enabled target that is not marked for deletion, but not `AcceptsWorkloads`: an administrator can prepare storage
before the target accepts workloads.

`POST /{id}/validate` is an operational health refresh, not request validation. It rebuilds a client from the stored credential, probes Kubernetes health and namespace capabilities, verifies the stable cluster identity, and compare-and-sets only the observational fields when the target revision and connection version are unchanged.

## Client lifecycle

`IKubernetesClientProvider` resolves a target from MongoDB on every request and compares durable revision and connection version with its cache. Metadata-only revisions reuse the transport; credential rotation rebuilds it. Disabled or missing targets raise a sanitized `DeploymentTargetUnavailableException`. Degraded-but-enabled targets still return a client so reconciliation can recover.

Invalidated clients are retained until provider shutdown because callers receive `IKubernetes` directly and may still be using an earlier instance. This favors no use-after-dispose over immediate socket reclamation; rotations are administrative and expected to be infrequent.

## When the cluster does not answer

vPole checks each running deployment about every five minutes. If a check fails, the deployment shows the failure and
vPole repeats the check. Whether a function that already serves goes on depends on the reason:

- **The cluster did not answer.** The API server cannot be reached, the connection is cut off, the call times out, or
  the answer is HTTP 429, 502, 503 or 504. The function keeps serving with the pods that run.
- **Anything else** stops the function until a check succeeds, also when the cluster stops answering later. Requests get
  503 and timers wait, except during the short repeated checks. Examples are a refused permission, a certificate that is
  not accepted, a disabled target, and a network policy or [pod security](workload-placement.md#pod-security) level that
  vPole found missing or changed and could not repair.

While a function serves for this reason:

- **No pod starts or stops.** A function without a ready pod answers 503 `function_placement_unavailable`, and its
  timers wait. After a restart of vPole this applies to every function, because vPole does not know the running pods
  then.
- **Changes wait.** A new revision does not start, and the old one keeps serving. A function that is being deleted gets
  no more requests.
- **Network policies stay as they are in the cluster.** If a tenant removes a permission, for example internet access,
  the running pods keep it until a check succeeds. vPole also does not see what others change in the policies.

**A check can also end without a result.** This happens when its first step, the check of the namespace and its common
policies, meets a lost connection, a timeout, a certificate that is not accepted or an unreadable answer. vPole then repeats the check after about five
minutes. A function that was already stopped stays stopped. A healthy one is treated as healthy until then:

- vPole may try to start pods for it. This normally fails while the cluster cannot be reached, and callers can get
  another 503 code. If the cluster comes back, a pod can start before the next check.
- vPole also checks the namespace of the function on its own. After three failed attempts, usually within a few minutes,
  the next check of the function fails, and the rules above apply.

There is no time limit, because vPole learns nothing new while it waits. When the cluster answers again, the next check
decides. With the default pauses between attempts this can take up to about 30 minutes. When a check ends for this
reason and functions may keep serving, the log of vPole has a warning with `resource-deployment-no-answer`.

**Known limit.** In two rare cases vPole can lose what a check just saw about a changed network policy of a function or its
runtime cell:

- vPole stops or crashes before it saves the result of the check.
- Another check of the runtime cell, which ran before the change, ends successfully a moment later.

If the cluster stops answering right after that, the function keeps serving until the cluster answers a check. Stopping
after every check without a result would close the first gap, but it would also stop functions that must keep serving.

Web services and databases serve without vPole, so a failed check does not stop them. Private access sessions to them end
when their check fails, whatever the reason, but not when it only ends without a result.

## NetworkPolicy enforcement readiness

New and bootstrap targets default to `Unknown` enforcement and cannot admit workloads.
Healthy Kubernetes API access and permission discovery do **not** prove that a CNI enforces
NetworkPolicy. Logical resource groups can still be created.

The target probe checks the platform identity's `get`, `create`, `update`, `patch`, and `delete`
authorization for cluster-scoped `namespaces` and `networking.k8s.io/networkpolicies` across
Pole-managed namespaces, and `list` on NetworkPolicies, which finds the policies of a connection's former
sources. Missing NetworkPolicy writer permissions mark the target degraded
and workload readiness `EnforcementRequired` with reason `WriterPermissionsMissing`. A CNI
attestation remains a separate operator decision; an RBAC check is not enforcement evidence.

The probe also checks `create` and `patch` on `serviceaccounts`, which runtime cells need to turn off API token
mounting. A missing permission marks the target degraded with `InsufficientServiceAccountPermissions`; it does not
change the workload readiness above.

A platform administrator records an operator attestation with
`PUT /api/v1/platform/deployment-targets/{id}/network-policy`:

```json
{
    "enforcement": "Supported",
    "allowIsolationNotEnforced": false,
    "enforcedFromPodStart": false,
    "revision": 1
}
```

`enforcement` accepts `Supported`, `Unsupported`, or `Unknown`. Before declaring support,
the operator must establish enforcement in that specific cluster (for example using an
independent connectivity/conformance test). Pole records `OperatorAttestation`, a safe fixed
reason, and server time; this is not an active probe. The evidence is tied to the cluster
identity and credential version. Credential rotation invalidates the attestation and override;
record a fresh attestation after validating the new connection.

### The start of a pod

A policy can be enforced and still take effect too late. On K3s with its built-in network policy controller, a new pod
runs before the rules for it exist. `enforcedFromPodStart` says whether policies on this cluster are in effect from the
first moment of a pod:

| Value    | Meaning                                                                                              |
| -------- | ---------------------------------------------------------------------------------------------------- |
| `false`  | The default, also for clusters that were connected before the setting existed. Pods wait             |
| `true`   | An administrator has confirmed it. Pods do not wait. Accepted only with `"enforcement": "Supported"` |
| Left out | The stored value stays                                                                               |

The wait is an init container, `vpole-wait-for-the-network-policy`, in the pods of web services, functions and
Redis. The code of the tenant, or Redis, starts after it. It ends when the DNS server answers and the API server, which
these pods may never reach, is closed three times in a row. This took 6 to 9 seconds on K3s in our tests. There is no
limit: when the policy never takes effect, the code or Redis never starts, and the instance shows the reason
`WaitingForNetworkPolicy`.

**Find the right value.** On K3s with its built-in controller, do not confirm. On another cluster, start pods that try a
closed address from their first moment:

```yaml
apiVersion: v1
kind: Namespace
metadata:
    name: policy-check
---
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
    name: deny-egress
    namespace: policy-check
spec:
    podSelector: {}
    policyTypes: [Egress]
---
apiVersion: batch/v1
kind: Job
metadata:
    name: policy-check
    namespace: policy-check
spec:
    parallelism: 10
    completions: 10
    template:
        spec:
            restartPolicy: Never
            securityContext:
                runAsNonRoot: true
                runAsUser: 65532
                seccompProfile:
                    type: RuntimeDefault
            containers:
                - name: check
                  image: docker.io/library/busybox:1.37.0
                  securityContext:
                      allowPrivilegeEscalation: false
                      capabilities:
                          drop: [ALL]
                  command:
                      - sh
                      - -c
                      - |
                          for i in $(seq 20); do
                            nc -z -w 1 "$KUBERNETES_SERVICE_HOST" "$KUBERNETES_SERVICE_PORT" && echo reached
                            sleep 0.5
                          done
                          echo finished
```

1. Apply it without the NetworkPolicy. Every pod must print `reached`; otherwise the check proves nothing here. This run
   also loads the image on the nodes, because a pod that still loads it starts too late to show anything.
2. Delete the Job, apply everything and read `kubectl logs -n policy-check -l job-name=policy-check --tail=-1`.
3. Repeat step 2 several times, also while the cluster is busy. Confirm only if no pod ever printed `reached` and all
   printed `finished`. Then delete the namespace.

What else to know:

- **Restarts.** A change of the value restarts the pods of all web services and functions within minutes. A function
  stops for some seconds, and a request to it that needs more than 30 seconds is cut. Every Redis restarts too, see
  [what happens to its data](#upgrade-to-a-version-whose-redis-waits-for-its-network-policy).
- **What keeps and resets it.** It belongs to the connected cluster, so a new credential keeps it. A request with an
  `enforcement` other than `Supported` resets it to `false`.
- **What the wait proves.** Only the start of a pod, and only through the address of the API server: with IPv4 and IPv6
  it says nothing about the other family, and it cannot tell a closed API server from one that does not answer. It does
  not notice a policy that stops working later.
- **DNS.** Pods need a DNS server that their policies allow. If pods ask a server outside `kube-system/kube-dns`, such
  as a cache on the node, list it as the [network destination](#network-destinations) `cluster-dns`; otherwise they
  never start.
- **Without enforcement.** With `allowIsolationNotEnforced` and no supported enforcement, pods do not wait, because the
  wait could never end.
- **Image.** The wait uses BusyBox, pinned by digest. `Kubernetes:NetworkPolicyWait:Image` replaces it, for example with
  a copy in your own registry. The image needs BusyBox, and every node must be able to load it without credentials.
- **Console.** The administration area has a form for it under **Cluster**, **Network isolation**. Changes are in the
  audit log.

#### PostgreSQL pods do not wait

On a cluster with this gap, a new PostgreSQL pod can also reach closed addresses for a short time. vPole adds no wait to
it, and `enforcedFromPodStart` changes nothing for it.

- **What was measured.** On K3s, with clusters of one instance, all 114 measured pods could reach closed addresses at
  first. In 113 of them these addresses were closed before PostgreSQL started. In one, after a restart of the server node,
  the order was not certain. The starts shared a few nodes, so these numbers are no probability.
- **What it means.** In the 113 starts the rules were faster than PostgreSQL. Nothing enforces that order, so do not rely
  on it: the gap lasts until the network policy controller has written the rules, also when it is slow or fails at first.
- **What was not measured.** The full boot of a node, a restart of only the K3s process, the return of a former primary, a
  replica that joins, the job that restores a backup, and other network plugins.
- **If you need a guarantee,** use a network plugin that enforces policies from the first moment of a pod. The check above
  can show the gap on your cluster.

[Issue #516](https://github.com/vpole-cloud/vpole/issues/516) has the numbers and the options that were considered.

### How enforcement is stored and used

The domain stores separate `UnattestedNetworkPolicy` and `AttestedNetworkPolicy` states.
An attestation requires the observed cluster identity, connection version, and check timestamp;
an unattested target does not store empty identity or version placeholders. The aggregate's
`AttestNetworkPolicy` transition binds evidence to its current connection and advances both
target and workload-configuration revisions. Tests use the same transition as the API.

Provider contracts expose typed enforcement, readiness, reason, and evidence-source values.
Their JSON representation remains the documented strings; runtime workload writers use the
contract's `AllowsWorkloads` policy rather than comparing display strings. Mongo admission uses
typed member expressions, including comparisons against the target's current cluster identity
and connection version, and is verified against the replica-set integration fixture.

The explicit platform override `allowIsolationNotEnforced: true` permits admission without
supported enforcement and reports `IsolationNotEnforced`. Without this override, unsupported
and unknown targets fail closed, including transaction admission fences and placement discovery.
Changes advance target and workload configuration revisions, so stale placement admissions
cannot silently use earlier settings.

Platform target details, the state of the cluster for tenants, and tenant-scoped deployment
placement reads expose the current readiness. Deployment reads resolve current target metadata,
so revoking an attestation appears on the next read without waiting for workload reconciliation.
Reasons never contain provider errors, namespace names, or other tenants' workload identities.
Search `Applied` remains a workload lifecycle status; it is not evidence of isolation.

`EnforcementAttested` only describes the target's capability. RuntimeCell lifecycle creates
NetworkPolicies that deny all ingress and all egress except cluster DNS before the cell becomes Ready, and the workload writer
re-ensures that owned baseline before each apply. A failed or foreign policy keeps creation
and apply retryable or visibly conflicted. Kubernetes API acceptance is not synchronous proof
that the CNI has converged. The explicit `allowIsolationNotEnforced` override still causes Pole
to write policies but reports `IsolationNotEnforced` rather than claiming isolation. Host-network or
port-forward probes do not establish ordinary pod-to-pod enforcement.

Kubernetes does not promise that a policy blocks traffic between a pod and its own node. kube-router (K3s) and Cilium do
block connections from tenant pods to their node; check this when you use another network plugin. With kube-router, a new
pod may also have to wait about a second before its first allowed connection succeeds, so applications should retry.

The reconciliation worker rechecks current readiness immediately before an apply, covering
requests queued before an attestation was revoked. It records retryable
`NetworkPolicyEnforcementRequired` when blocked. Delete reconciliation remains available.
This check does not actively test the data plane or revoke already-running pods. Live validation
uses reachable positive controls and denied ordinary peer pods; externally deleted or tampered
policies are repaired by bounded reconciliation, with no claim of a zero-packet repair window.
Function revision provisioning, activation, and autoscaling also use this current-readiness
check at their shared Kubernetes writer: revision apply and replica increases require evidence
or the explicit override, even when the resource deployment was previously Applied. Diagnostic
reads, deletion, and replica reductions remain available after revocation.

## Stable technical names

Creating a deployment target requires an explicit `technicalName` using lowercase DNS-label
syntax, independently of `displayName`. The name is unique within the platform catalog and
immutable; ordinary updates can change the display label but cannot rename the technical identity.
The existing admin create request returns the named target at revision 1. No assignment endpoint
or inferred display-label name exists. Bootstrap explicitly uses `DeploymentTargets:Bootstrap:TechnicalName`
(default `local`). Connection validation, credentials and authorization keep their existing rules.
