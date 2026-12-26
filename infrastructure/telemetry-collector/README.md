# Telemetry collector

This chart installs the two parts of the telemetry collector that need to know the pods of the cluster. vPole runs the
third part, the exporter, in its own namespace.

> vPole does not run the exporter yet, so there is no reason to install this chart outside of tests. Follow
> [#197](https://github.com/vpole-cloud/vpole/issues/197).

| Part     | Runs as                | Does                                                                          | Cluster rights                                                                                   |
| -------- | ---------------------- | ----------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------ |
| Agent    | DaemonSet              | Reads container logs, scrapes declared metrics, asks the kubelet for CPU use  | `get`, `list`, `watch` on pods, namespaces, services and endpoint slices; `get` on `nodes/stats` |
| Receiver | Deployment, 2 replicas | Takes OTLP from web services and functions on ports 4317 and 4318             | `get`, `list`, `watch` on pods and namespaces                                                    |
| Exporter | StatefulSet, by vPole  | Routes data to the destinations of the tenants and keeps it while one is down | None                                                                                             |

Tenants choose the addresses that the exporter calls. That is why it is separate and has no Kubernetes identity.

## Install

The agent mounts `/var/log/pods` of the node and runs as root without any capability, so its namespace must allow this:

```sh
kubectl create namespace vpole-telemetry
kubectl label namespace vpole-telemetry pod-security.kubernetes.io/enforce=privileged
helm install vpole-telemetry infrastructure/telemetry-collector --namespace vpole-telemetry \
    --set namespacePrefix=prod-pole
```

`namespacePrefix` must equal the setting `kubernetes:NamespaceNamePrefix` of vPole. With another value the agent finds no
logs. It never opens log files of namespaces that are not runtime cells of this prefix.

The pods start when the Secrets `vpole-telemetry-agent-tls` and `vpole-telemetry-receiver-tls` exist. Each one holds
`tls.crt`, `tls.key` and `ca.crt` for the connection to the exporter.

## Values

| Value                                         | Default             | Meaning                                                                                                             |
| --------------------------------------------- | ------------------- | ------------------------------------------------------------------------------------------------------------------- |
| `image`                                       | Pinned by digest    | The Kubernetes distribution of the OpenTelemetry Collector. Tests check the default version only                    |
| `metrics.interval`, `metrics.timeout`         | `30s`, `10s`        | How often the agent scrapes, and how long it waits                                                                  |
| `metrics.limits`                              | 10,000 samples, ... | A target over any limit loses that whole scrape. Other targets keep theirs                                          |
| `metrics.dropManaged`                         | Empty               | Metrics of managed services that are not collected, as a regular expression                                         |
| `kubelet.insecureSkipVerify`                  | `false`             | For kubelets with a certificate that the cluster CA did not sign                                                    |
| `agent.statePath`                             | In `/var/lib`       | Directory on the node with the read positions of log files. Without it, a restarted agent sends the log files again |
| `agent.resources`, `receiver.resources`, etc. | See `values.yaml`   |                                                                                                                     |

## What can get lost

- **Destination down:** the exporter keeps data on its volume and tries again for up to one hour. A full queue drops data of
  this destination only.
- **Exporter replaced:** nothing is lost, also for a destination that refuses data at this moment.
- **Exporter killed:** up to 200 ms of data, which it holds in memory before it writes it to the queue.
- **Exporter not reachable:** logs wait in their files until Kubernetes rotates them. The agent keeps metrics for up to two
  minutes. An application that sends OTLP gets an error.
- **Metrics and OTLP while an agent or a receiver restarts:** scrapes of that node are skipped, and applications send to the
  other receiver.

## Identity

Data of a workload always carries the identity that the cluster knows, never the one that the workload claims. All parts
delete the attributes `vpole.*` and `k8s.*` that they get. The agent then finds the pod by its UID and the receiver by the
source address of the connection. Data without a pod of vPole is dropped.
