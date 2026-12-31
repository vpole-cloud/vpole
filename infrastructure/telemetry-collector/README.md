# Telemetry collector

This chart installs the two parts of the telemetry collector that need to know the pods of the cluster. vPole runs the
third part, the exporter, in its own namespace.

| Part     | Runs as                | Does                                                                          | Cluster rights                                                                                   |
| -------- | ---------------------- | ----------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------ |
| Agent    | DaemonSet              | Reads container logs, scrapes declared metrics, asks the kubelet for CPU use  | `get`, `list`, `watch` on pods, namespaces, services and endpoint slices; `get` on `nodes/stats` |
| Receiver | Deployment, 2 replicas | Takes OTLP from web services and functions on ports 4317 and 4318             | `get`, `list`, `watch` on pods and namespaces                                                    |
| Exporter | StatefulSet, by vPole  | Routes data to the destinations of the tenants and keeps it while one is down | None                                                                                             |

Tenants choose the addresses that the exporter calls. That is why it is separate and has no Kubernetes identity.

The exporter follows HTTP redirects, and the collector has no setting against it. It sends all configured headers to the new
address too, also to another host and without TLS, so a destination has to be trusted with its credentials.

A destination can also point at the exporter's own pod, where no NetworkPolicy applies. The OTLP port there needs a client
certificate, and the health and metrics ports take no commands. A test fails when the exporter gets another listener.

## Install

The agent mounts `/var/log/pods` of the node and runs as root without any capability, so its namespace must allow this:

```sh
kubectl create namespace vpole-telemetry
kubectl label namespace vpole-telemetry pod-security.kubernetes.io/enforce=privileged
helm install vpole-telemetry infrastructure/telemetry-collector --namespace vpole-telemetry \
    --set namespacePrefix=prod-pole
```

`namespacePrefix` is the setting `kubernetes:NamespaceNamePrefix` of vPole, in lower case. With another value the agent finds no
logs. It never opens log files of namespaces that are not runtime cells of this prefix.

Then add the agent to the cluster settings of vPole as the network source `telemetry/collector`, as
[deployment targets](../../docs/deployment-targets.md#telemetry-collector) describes. The label
`app.kubernetes.io/instance` is the name of the Helm release. With this source, vPole opens the metrics ports of the
workloads to the agent, starts the exporter in the namespace `vpole-telemetry-export`, and writes the client certificates of
the agent and the receiver into the namespace of the chart. Their pods wait for these Secrets, so do not use `helm --wait`
before the source is set.

For OTLP of web services and functions, also add the receiver as the
[network destination](../../docs/deployment-targets.md#telemetry-collector) `telemetry/collector`.

vPole finds the DaemonSet and the Deployment of this chart by their labels, so the release can have any name. Without them it
starts no exporter and writes no certificates: the source can also be another Prometheus that only reads the metrics. vPole
looks every five minutes, so the exporter can start up to five minutes after the installation.

vPole starts the exporter only when the cluster settings attest that the cluster enforces NetworkPolicies. Tenants choose
the addresses that the exporter calls, and only a NetworkPolicy keeps it away from the inside of the cluster.

Ask vPole what is still missing, as a platform administrator:

```http
GET /api/v1/platform/telemetry/collector
```

`problems` is empty when everything works. Otherwise it lists what to do, in the order of the installation:

| Problem                     | What to do                                                                                                                                                                                                                                                    |
| --------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `ClusterNotConfigured`      | Connect a cluster. vPole then starts the exporter by itself                                                                                                                                                                                                   |
| `ClusterDisabled`           | Enable the cluster. While it is disabled or being removed, the exporter is stopped                                                                                                                                                                            |
| `NetworkSourceMissing`      | Add the network source `telemetry/collector`                                                                                                                                                                                                                  |
| `NetworkDestinationMissing` | Add the network destination `telemetry/collector` with the pods of the receiver. Without it only OTLP of applications is missing                                                                                                                              |
| `NetworkPolicyNotEnforced`  | Attest NetworkPolicy enforcement in the cluster settings, after you have checked it                                                                                                                                                                           |
| `ClusterUnavailable`        | Check the connection, and whether vPole may read the namespaces of the collector                                                                                                                                                                              |
| `ChartNotInstalled`         | Install this chart in the namespace that the network source names                                                                                                                                                                                             |
| `ChartVersionDiffers`       | Upgrade the chart to `expectedChartVersion`                                                                                                                                                                                                                   |
| `NamespacePrefixDiffers`    | Set `namespacePrefix` to `expectedNamespacePrefix`                                                                                                                                                                                                            |
| `CertificatesMissing`       | Wait five minutes. If it stays, delete a Secret of the same name that vPole did not write                                                                                                                                                                     |
| `AgentNotReady`             | Look at the pods of the DaemonSet                                                                                                                                                                                                                             |
| `ReceiverNotReady`          | Look at the pods of the receiver                                                                                                                                                                                                                              |
| `ExporterNotStarted`        | Solve the problems above, then wait up to five minutes. If it stays, look at the log of vPole                                                                                                                                                                 |
| `ExporterNetworkOpen`       | Look at the log of the init container `wait-for-network-policy`. Mostly the API server has a public address: list it as a [network destination](../../docs/deployment-targets.md#network-destinations). See also [the wait for the network policy](#exporter) |
| `ExporterNotReady`          | Look at the pods in `vpole-telemetry-export` and at the log of vPole. While a pod is being replaced, this is normal for some seconds                                                                                                                          |
| `DestinationsLeftOut`       | `exporter.leftOut` counts destinations without data by reason. For `NoCapacity`, see [storage](#exporter), the rest is up to the tenants                                                                                                                      |

## Upgrade

Upgrade the chart together with vPole, with the values of the installation:

```sh
helm upgrade vpole-telemetry infrastructure/telemetry-collector --namespace vpole-telemetry \
    --reset-then-reuse-values
```

Until then the installation check reports `ChartVersionDiffers`, and the collector goes on with the old chart. The agents and
the receivers are replaced, see [what can get lost](#what-can-get-lost).

| Version | Change                                                                                                                                   |
| ------- | ---------------------------------------------------------------------------------------------------------------------------------------- |
| 0.3.0   | The destinations of web services no longer get the lines of `vpole-wait-for-the-network-policy`. With an older chart they still get them |

## Exporter

vPole creates everything in the namespace of the exporter. Its settings are in the section `Telemetry:Exporter` of vPole:

| Setting                 | Default                  | Meaning                                                            |
| ----------------------- | ------------------------ | ------------------------------------------------------------------ |
| `Image`, `CleanupImage` | Pinned by digest         | The collector and the BusyBox of its init containers, for a mirror |
| `Namespace`             | `vpole-telemetry-export` | With another one, set `exporter.host` of this chart too            |
| `StorageClassName`      | Default of the cluster   | Storage class of the queues                                        |
| `StorageGib`            | `20`                     | Volume of each of the two pods                                     |

- **Storage.** Every signal of a destination needs 24 MiB on each volume, so 20 GiB hold about 280 destinations with all three
  signals. When there is no room, the newest destinations are left out and the others go on. Groups in which no
  service follows the default take only spare room: a signal that only they would send has a queue while every queue on the
  volume can have 64 MiB, about 35 destinations with all three signals on 20 GiB. Beyond that vPole leaves the signal out
  without a report, until a service follows the default. The storage settings apply only when vPole creates the exporter:
  Kubernetes does not change the volumes of an existing one. For another size, delete the StatefulSet
  `vpole-telemetry-exporter`. Its volumes and the data that waits there go with it, and vPole creates it again.
- **Changes** of destinations, bindings and credentials reach the exporter together, after ten quiet seconds and at most a
  minute after the first one. Its pods are replaced one at a time, at most every two minutes.
- **A rollout** takes about two minutes. The second old pod stays until the first new one has been ready for 45 seconds,
  because the agent and the receiver find the pods through DNS and ask again only after 30 seconds. The next rollout waits in
  the same way, also an urgent one. Applications can still [get errors](#what-can-get-lost) in some cases.
- **Urgent changes** skip the ten seconds and start as soon as the last rollout has ended: changed cluster settings,
  such as the network source or an allowed address, and a consumer that gets or loses access to a Secret of a destination, or to some of
  its keys. The new consumer does not have to be a destination.
- **The wait for the network policy.** A pod of the exporter starts the collector only when it can no longer reach the API
  server, because only then its network policy is in effect. Some network plugins never block a pod from its own node, and
  Kubernetes allows that. On a node that runs the API server, the exporter then waits for ever, and it needs another node.
- **A slow rollout** gets up to five minutes before the next one starts, also before an urgent one.
- **Credentials that must go.** When a destination is removed or loses its access, the next revision deletes the old
  configuration at once. The second old pod still sends with the old value for about a minute. Old pods that still run five
  minutes later are deleted too.
- **Wrong settings.** When the collector does not start and names a destination, vPole leaves that destination out until its
  settings change. When it names none, vPole leaves out all destinations that changed since the last working revision and tests
  them one by one, every ten minutes. One that fails twice stays out. The old pod keeps working meanwhile.
- **Internal addresses.** The exporter reaches public IPv4 addresses and nothing in private ranges. The network destinations
  `telemetry-endpoint/<name>` in the cluster settings [open an address](../../docs/deployment-targets.md#network-destinations)
  to it, and so to the telemetry destinations of every tenant.
- **Public addresses of the cluster.** If the nodes, the API server or other internal services have public IPv4 addresses,
  the exporter reaches them there, and so can every tenant. List these addresses as
  [network destinations](../../docs/deployment-targets.md#network-destinations): that closes them for the exporter, unless the
  name begins with `telemetry-endpoint/`.
- **Start.** The collector starts when its network policy is in effect: the DNS server answers, and the API server is closed
  three times in a row. Otherwise the pod waits, and an old one keeps working. This is a check at the start only. When a policy
  is removed or not enforced later, a running pod does not notice it.
- **Certificates** are renewed 30 days before they end, and the collector reads them again by itself. The authority is valid
  for ten years. To replace it, delete the Secret `vpole-telemetry-exporter-authority` and restart the pods of all three parts
  when vPole has written the new Secrets.
- **State of the deliveries.** vPole reads the logs of the exporter and the receiver every 30 seconds, so its identity needs
  `get` on `pods/log` in both namespaces. Without this right everything is delivered as before, but the destinations keep their
  last state or show no data, and the log of vPole says why.
- **Stop.** Without the network source or this chart, vPole stops the exporter within five minutes and deletes the
  credentials there. Its volumes stay. To remove the collector, delete the source, wait until the exporter has no pods, then
  uninstall this chart and delete both namespaces. An error of the Kubernetes API stops nothing.

## Values

| Value                                         | Default             | Meaning                                                                                                                                                                                                                                |
| --------------------------------------------- | ------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `image`                                       | Pinned by digest    | The Kubernetes distribution of the OpenTelemetry Collector. Tests check the default version only                                                                                                                                       |
| `metrics.interval`, `metrics.timeout`         | `30s`, `10s`        | How often the agent scrapes, and how long it waits                                                                                                                                                                                     |
| `metrics.limits`                              | 10,000 samples, ... | A target over any limit loses that whole scrape. Other targets keep theirs                                                                                                                                                             |
| `metrics.dropManaged`                         | S3 latency buckets  | Metrics of managed services that are not collected, as a regular expression. By default the buckets of two SeaweedFS histograms: the sample limit then lasts for about 500 S3 buckets and not 67, but there are no latency percentiles |
| `kubelet.insecureSkipVerify`                  | `false`             | For kubelets with a certificate that the cluster CA did not sign                                                                                                                                                                       |
| `agent.statePath`                             | In `/var/lib`       | Directory on the node with the read positions of log files. Without it, a restarted agent sends the log files again                                                                                                                    |
| `agent.resources`, `receiver.resources`, etc. | See `values.yaml`   |                                                                                                                                                                                                                                        |

## What can get lost

- **Destination down:** the exporter keeps data on its volume and tries again for up to one hour. A full queue drops data of
  this destination only.
- **Exporter replaced:** nothing is lost, also for a destination that refuses data at this moment. From Kubernetes 1.34 on,
  applications get no error during a rollout, also when they never repeat a request. An older Kubernetes does not wait the 45
  seconds between the pods, so there applications get errors for 10 to 25 seconds in every rollout. With any version, errors
  for some seconds are possible when:
    - the DNS server of the cluster keeps answers for more than about ten seconds;
    - a rollout is not finished after five minutes, and the next one starts;
    - wrong settings of a destination stop a new pod, and vPole replaces the pods again without that destination;
    - a pod is not ready or has just restarted, and a rollout starts within 45 seconds.
- **New service:** when the exporter already knows the default of the group, it delivers from the first line. A new service
  that sends nothing or has its own destination is an exception for the exporter only after the next rollout. Until then,
  usually for one or two minutes, its data goes to the default of its group. The first data of a new service is lost when:
    - its group has no default, and it has its own destination;
    - the default was chosen just before, and the exporter does not have it yet;
    - the destination of the default cannot be used, for example because of its settings or credentials;
    - it is the first one that follows the default, and the volume had [no spare room](#exporter) for it, or the group is not
      among the 100 oldest with a default in its tenant and the 2,000 oldest of all tenants. Nothing reports this case before.
- **Exporter killed:** nothing that it accepted was lost in tests. A request that it was reading is sent again.
- **Exporter not reachable:** logs wait in their files until Kubernetes rotates them, also when the agent is replaced
  meanwhile. The agent keeps metrics for up to two minutes. An application that sends OTLP gets an error after some
  seconds. Its text can contain the internal address of a pod of the exporter, because the collector passes the text on and
  has no setting for it. Only the agent and the receiver can reach this address.
- **Large data:** a log line of more than 256 KiB becomes several records. The receiver refuses requests of more than 4 MiB.
- **Metrics and OTLP while an agent or a receiver restarts:** scrapes of that node are skipped, and applications send to the
  other receiver.
- **OTLP without the right header:** see [identity](#identity).

## Identity

Data of a workload always carries the identity that the cluster knows, never the one that the workload claims. The agent and
the receiver delete the attributes `vpole.*` and `k8s.*` that a workload sends. The agent then finds the pod by its UID and
the receiver by the source address of the connection. Data without a pod of vPole is dropped. The exporter trusts the
resource attributes that it gets, and takes data only from holders of a client certificate.

The receiver can know a deleted pod for up to 30 seconds more, and a new pod can get its address in this time. So OTLP needs
the header `x-vpole-deployment` with the ID of the deployment, which vPole puts into `OTEL_EXPORTER_OTLP_HEADERS`. Data
without this header, or with another ID than the pod at that address has, is dropped, and the application gets no error.
The header is no secret and cannot choose an identity. The receiver writes every 15 seconds into its log what it has dropped,
and vPole [reads these lines](../../src/features/Telemetry/README.md#delivery-state):

- `vpole.missing_header.logs{vpole.tenant.id=…,vpole.resource.id=…} 40`, and the same for `metrics` and `traces`. The page of
  the service shows it. It is mostly an application that sets its headers in the code.
- `vpole.other_header.logs{} 40`. It names nobody, because the address belonged to somebody else. A platform administrator sees
  the sum as `droppedWithOtherHeader` at `GET /api/v1/platform/telemetry/collector`. A few after a rollout are normal.

Attributes of span links are the exception: the collector cannot change them. Only the resource attributes say where data
comes from.

[`files/sources.json`](files/sources.json) lists the containers and metrics ports of each resource type. It repeats what the
features of vPole declare, and a test compares the two. Other containers with the labels of a resource, such as the internal
PostgreSQL cluster of a SeaweedFS service, have neither their logs nor their metrics collected. Their CPU and memory count.

A web service sends the logs of every container, except the init container `vpole-wait-for-the-network-policy` that vPole
[adds](../../docs/deployment-targets.md#the-start-of-a-pod). The agent does not read its files.
