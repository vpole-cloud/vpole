# Installation

vPole does not have a production installer yet. The only supported way to run it today is from
source with .NET Aspire. The control plane runs in containers on your machine, and it deploys
workloads into a Kubernetes cluster that you provide.

The Helm chart in `infrastructure/chart` is not an installer. It contains only the Let's Encrypt
`ClusterIssuer` that workloads use for HTTPS.

The server and the web console are also published as [container images](container-images.md) for
running the control plane in a cluster, but you write its manifests yourself.

## How the pieces fit

| Part          | Runs where                      | Contains                                                  |
| ------------- | ------------------------------- | --------------------------------------------------------- |
| Control plane | Your machine, through Aspire    | vPole API, web console, MongoDB, Keycloak, RabbitMQ       |
| Workloads     | Your Kubernetes cluster         | Web services, databases, functions, their networking      |
| Connection    | Kubeconfig on the control plane | One context; vPole stores it encrypted on the first start |

## 1. Prepare your machine

- The .NET SDK version pinned in [`global.json`](../global.json).
- Node.js, then install the frontend dependencies once: `npm ci --prefix src/api/frontend`.
- The [Aspire CLI](https://aspire.dev).
- Docker or Podman. With Podman, set `ASPIRE_CONTAINER_RUNTIME=podman` for Aspire. Testcontainers
  and the test lab also need the Podman API socket
  (`systemctl --user enable --now podman.socket`) with `DOCKER_HOST` pointing at it.

## 2. Prepare the Kubernetes cluster

A single-node [k3s](https://k3s.io) cluster on Linux is the recommended starting point. Multi-node
clusters work too.

| Component                                                              | Why vPole needs it                                   | On k3s                              |
| ---------------------------------------------------------------------- | ---------------------------------------------------- | ----------------------------------- |
| Ingress controller                                                     | Public hostnames for web services (class `traefik`)  | Included (Traefik)                  |
| NetworkPolicy enforcement                                              | Default-deny isolation between tenants and resources | Included                            |
| Default storage class                                                  | Volumes for PostgreSQL and Redis                     | Included (`local-path`)             |
| [cert-manager](https://cert-manager.io)                                | TLS certificates for hostnames                       | Install                             |
| `letsencrypt-prod` `ClusterIssuer`                                     | The issuer that web service ingresses reference      | Install from `infrastructure/chart` |
| [CloudNativePG](https://cloudnative-pg.io) and its Barman Cloud plugin | PostgreSQL clusters and their backups                | Install                             |

Install the issuer after cert-manager:

```sh
helm install pole-platform infrastructure/chart --set letsencrypt.email=you@example.com
```

The kubeconfig identity must be able to manage namespaces, NetworkPolicies, ServiceAccounts and workload
resources. In a home lab, a cluster-admin context is the simplest choice. vPole checks the
namespace, NetworkPolicy and ServiceAccount permissions when it validates the connection. An identity with fewer rights
also needs to [read the address of the API server](deployment-targets.md#network-destinations), and to `get` and `delete`
`pods` in the namespaces of resource groups. Without the right to pods, a Redis that an outdated
[wait for its network policy](deployment-targets.md#upgrade-to-a-version-whose-redis-waits-for-its-network-policy) holds
does not start by itself.

The [Kubernetes test lab](../infrastructure/kubernetes-lab/README.md) builds disposable k3d clusters
with this whole component set. Use it as a reference for working versions, or to run the test
suites. It is not meant for real workloads.

## 3. Configure the network

Steps 1 to 5 are only needed when workloads should be reachable from the internet.

1. **Domain.** Point a domain at your public IP, with a wildcard for generated hostnames:

    ```text
    A  apps.example.com    -> <public IP>
    A  *.apps.example.com  -> <public IP>
    ```

2. **Stable internal IP.** Give the server a static address or a DHCP reservation, so port
   forwarding keeps working after reboots.
3. **Port forwarding.** Forward TCP 80 and 443 from the router to the server. Let's Encrypt needs
   port 80 for HTTP-01 validation.
4. **Base domain.** Set the deployment target's public base domain to your domain. The default is
   `apps.localhost`. On the first start, the value comes from
   `DeploymentTargets:Bootstrap:WorkloadConfiguration:Ingress:PublicBaseDomain` in
   `src/api/Pole.Server/appsettings.json`, or from the matching environment variable.
5. **Ingress traffic into isolated namespaces.** Every workload namespace denies traffic by default.
   Declare the ingress controller as a network source, so that it can reach web services. See
   [deployment target bootstrap](deployment-targets.md#bootstrap) for the configuration and a
   Traefik example.
6. **Traffic from isolated namespaces.** PostgreSQL and replicated SeaweedFS need the Kubernetes API, and backups
   need their object storage. Declare both as
   [network destinations](deployment-targets.md#network-destinations). vPole itself also reads from the
   [backup storage](deployment-targets.md#backup-storage).
7. **The start of pods.** Pods of web services and functions wait until their network policy is in effect, about 6 to 9
   seconds on K3s. K3s with its built-in network policy controller needs this. Other clusters may not: see
   [the start of a pod](deployment-targets.md#the-start-of-a-pod), also for nodes that can load images only from your
   own registry.

The bootstrap settings are read only while no deployment target exists. After the first start,
MongoDB is the source of truth. Change the target through the platform API instead.

### Proxies in front of vPole

When the vPole API is reached through a reverse proxy or an ingress, list the proxy addresses so
that audit records name the client and not the proxy. Set `Network:TrustedProxies` to IP addresses
or CIDR networks, for example in `appsettings.json` or with the environment variables
`Network__TrustedProxies__0=10.42.0.0/16`:

```json
{ "Network": { "TrustedProxies": ["10.42.0.0/16"] } }
```

vPole then reads the client from `X-Forwarded-For` and the scheme the client used from
`X-Forwarded-Proto`, walking back only through listed proxies. A client cannot choose its recorded
address or scheme as long as each listed proxy sets these headers rather than passing on the ones it
received. A proxy that terminates TLS must set `X-Forwarded-Proto: https`; vPole needs it for HTTPS
redirection and Private Access sessions. A forwarded `wss` or `ws`, which Traefik sends for WebSocket
requests, counts as `https` or `http`. Without entries, the connection's address is used and
forwarded headers are ignored. An invalid entry stops vPole at startup, including a network with
host bits set: write `10.42.0.0/16`, not `10.42.0.7/16`. List only addresses that
belong to your proxies: any listed address can name any client address and scheme.

## 4. Create the encryption key

vPole encrypts secrets and stored credentials with a key that you create and back up. It never
generates the key itself, and it refuses to start without one. Follow
[envelope encryption: bootstrap a key](envelope-encryption.md#bootstrap-a-key), then set the three
AppHost parameters described in
[Aspire local development](envelope-encryption.md#aspire-local-development).

Back up the key file. Without it, the encrypted data cannot be recovered.

## 5. Start vPole

Select the cluster as the current kubeconfig context, then run from the repository root:

```sh
aspire run --apphost src/api/Pole.AppHost/Pole.AppHost.csproj
```

On the first start, vPole connects to the current context and registers it as the default
deployment target. The web console runs at `http://localhost:5173`. The Aspire dashboard shows
every resource, its logs and its endpoints.

Development defaults for MongoDB, RabbitMQ and Keycloak credentials are in
`src/api/Pole.AppHost/appsettings.Development.json`. Override them with AppHost user secrets
before you expose anything beyond your machine.

### MongoDB databases

vPole reads its MongoDB connection from the connection string `pole-database`
(`ConnectionStrings__pole-database` as an environment variable). The string can also name the
database, as in `mongodb://mongo.example:27017/vpole?replicaSet=rs0`. Without a name, vPole uses
`pole-database`. MongoDB also looks for the user in the named database, so add `authSource=admin` if the
user is defined in `admin`.

| Data                                                   | Database                                                                            |
| ------------------------------------------------------ | ----------------------------------------------------------------------------------- |
| Everything vPole stores, and Hangfire's jobs and locks | The one the connection string names                                                 |
| Orleans cluster membership and Functions coordination  | The one the connection string names, unless `Functions:Orleans:DatabaseName` is set |

Several installations can share a MongoDB server when each has its own database. Give each its own RabbitMQ
virtual host too, because the queue names are fixed, and its own Redis server for realtime, because Redis
channels ignore the database number.

**Upgrading an installation whose connection string names another database.** Earlier versions kept
the Hangfire data in `pole-database` even then.

- **Stop the old version before you start the new one, this one time.** Hangfire also holds the lock
  for each SeaweedFS bucket. Side by side, the two versions would lock in different databases, and the
  old one could recreate a bucket that the new one has just purged.
- Hangfire starts empty in the configured database. vPole registers its recurring jobs again, and they
  repeat the source builds, GitOps synchronizations, backups and runtime cell checks that were waiting.
- The `hangfire.*` collections in `pole-database` are no longer used. Delete them if no other
  installation uses them.

**Upgrading an installation that keeps its data.** Earlier versions kept the Orleans data in `pole-orleans`
by default. It holds a scale counter for each Function revision; without it, vPole
[continues from the Deployments](../src/features/Functions/docs/runtime-architecture.md#lost-or-older-orleans-state),
but no longer knows operations that were still open. An installation that starts with an empty database needs no step.

- **Only this installation uses `pole-orleans`:** set `Functions:Orleans:DatabaseName` to `pole-orleans`.
  Nothing else changes.
- **Several installations share it:** stop the old version, copy the counters to the configured database,
  here `vpole`, and only then start the new version. Side by side, the two versions would scale Functions
  without seeing each other's requests. `Functions_` is the default `Functions:Orleans:CollectionPrefix`;
  use your own if you set one, because the command reports no error when it finds nothing.

    ```sh
    mongosh "mongodb://mongo.example:27017/pole-orleans?replicaSet=rs0" --eval '
      db.getCollection("Functions_function-revision-coordination").aggregate([{ $merge: {
        into: { db: "vpole", coll: "Functions_function-revision-coordination" },
        whenMatched: "keepExisting"
      } }])'
    ```

- vPole does not delete `pole-orleans`. Delete it when no installation uses it.

## Optional features

- **Source builds** (GitHub → BuildKit → Harbor) need the explicit-start `pole-harbor` and
  `pole-buildkit` resources and a GitHub App. See [GitHub source build E2E](github-source-build-e2e.md).
- **Private access** lets the `pole` CLI reach tenant databases. vPole runs an Access Gateway in
  the cluster for this. See [Private Access operations](private-access.md).
- **Telemetry collector.** Install the [chart](../infrastructure/telemetry-collector/README.md) to send logs and metrics of
  workloads to the telemetry destinations of their tenants. vPole then runs an exporter in the namespace
  `vpole-telemetry-export`. The kubeconfig identity of vPole must be able to create this namespace, to manage StatefulSets,
  Services, Secrets and NetworkPolicies there, and to list and delete pods and read their logs (`pods/log`) there. In the
  namespace of the chart it must manage Secrets, list DaemonSets, Deployments and pods, and read the logs of these pods.
- **Client location in the audit log.** Audit records keep the client address, user agent and
  session of user and token changes; set `Audit:RecordRequestContext` to `false` to keep none.
  To add the country, city and network of public addresses, download an MMDB database and list it
  under `Audit:Network:Databases`, as described below.

### IP databases for the audit log

vPole ships and downloads no IP database. You choose a provider, accept its licence, download the
file and keep it updated, for example with a scheduled job that writes a new file and renames it
over the old one; vPole reads a changed file again. List databases in priority order:

```json
{
    "Audit": {
        "Network": {
            "Databases": [
                {
                    "Path": "/var/lib/vpole/dbip-city-lite.mmdb",
                    "Format": "geoip2",
                    "Provider": "DB-IP",
                    "Attribution": "IP Geolocation by DB-IP",
                    "AttributionUrl": "https://db-ip.com"
                },
                {
                    "Path": "/var/lib/vpole/dbip-asn-lite.mmdb",
                    "Format": "geoip2",
                    "Provider": "DB-IP",
                    "Attribution": "IP Geolocation by DB-IP",
                    "AttributionUrl": "https://db-ip.com"
                }
            ]
        }
    }
}
```

`Format` is `geoip2` for MaxMind and DB-IP files and `ipinfo` for IPinfo files. The console shows
`Attribution`, linked to `AttributionUrl`, next to the data each database supplied, so set them
to the credit your provider's licence asks for. `Path` may be a symbolic link, such as a file in a
mounted Kubernetes volume: vPole notices when its target changes. Free databases commonly used, as their terms read
when this guide was written (check the current terms yourself; this is not legal advice):

- **DB-IP Lite** (country, city and ASN files): CC BY 4.0, no account. The licence asks for a
  link to DB-IP.com, such as "IP Geolocation by DB-IP". Updated monthly.
- **MaxMind GeoLite2** (country, city and ASN files): a free account and licence key, under the
  GeoLite2 End User License Agreement, which forbids redistributing the files. Read it for the
  attribution it asks for.
- **IPinfo Lite** (country and ASN in one file): a free account token. IPinfo describes the data
  as free for commercial and non-commercial use with the attribution "IP address data is powered
  by IPinfo"; its general terms of service also apply, so read both.

Lookups are local: vPole sends no address to the provider.

## Next steps

- [Aspire local development](aspire-local-development.md): data resets, validation and
  troubleshooting.
- [Deployment targets](deployment-targets.md): the connection to the cluster and its settings.
- [Testing](testing.md): running the test suites.
