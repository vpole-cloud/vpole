# Container images

vPole publishes its components as container images on GitHub Container Registry. They are the
building blocks for running vPole in a cluster. vPole has no production installer yet (see
[installation](installation.md)), so you write the Deployments, Services and Ingress yourself.

| Image                                      | Built from                                | Contains                                                  |
| ------------------------------------------ | ----------------------------------------- | --------------------------------------------------------- |
| `ghcr.io/vpole-cloud/vpole-server`         | `src/api/Pole.Server/Dockerfile`          | API server and functions gateway                          |
| `ghcr.io/vpole-cloud/vpole-console`        | `src/api/frontend/Dockerfile`             | Web console served by nginx                               |
| `ghcr.io/vpole-cloud/vpole-access-gateway` | `src/tools/Pole.AccessGateway/Dockerfile` | Private Access gateway, which vPole deploys into a target |

You do not deploy the Access Gateway yourself: set its image in `PrivateAccess__GatewayImage` and vPole
runs it (see [Private Access operations](private-access.md)). Use the same commit tag as the server.

## Tags

The [Images workflow](../.github/workflows/images.yml) builds the images for `linux/amd64`.

| Event            | Tags                                 |
| ---------------- | ------------------------------------ |
| Push to `master` | `sha-<short commit>`, `edge`         |
| Tag `v1.2.3`     | `1.2.3`, `1.2`, `sha-<short commit>` |
| Pull request     | Built, not published                 |
| Other branches   | Built on manual runs, not published  |

There is no `latest` tag. Deploy a `sha-` or version tag, or the image digest, not `edge`. Every published image has an SBOM
and SLSA build provenance. Verify the provenance with
`gh attestation verify oci://ghcr.io/vpole-cloud/vpole-server:<tag> --owner vpole-cloud`.

## vpole-server

The server listens on three HTTP ports as an unprivileged user:

| Port | Serves                                      |
| ---- | ------------------------------------------- |
| 8080 | API, realtime hub and functions control API |
| 8081 | Public functions gateway                    |
| 8082 | Internal functions gateway                  |

Its configuration is the same as in the Aspire composition: MongoDB, RabbitMQ, Keycloak, the
envelope encryption key and the deployment target. Pass it as environment variables in the
`Section__Key` form. [MongoDB databases](installation.md#mongodb-databases) explains which databases
vPole uses. Settings that depend on the console's public origin:

- `Invitations__FrontendUrl`: the console origin, used in invitation and account setup links.
- `Realtime__Enabled=true` and `Realtime__AllowedOrigins__0`: the console origin. The realtime hub
  rejects connections from any origin outside this list, including its own. It also needs the
  key-protection certificate from [realtime hosting](realtime-hosting.md). Without realtime, start
  the console with `VPOLE_REALTIME_ENABLED=false`.

Set `Functions__PublicUrl` to the address under which callers reach port 8081, for example
`https://functions.example.com`, without `/functions`, which vPole adds. vPole only shows it, so that people can see the full address of a public function; the
Ingress is yours. Without it the API returns no address. The server does not start with a value that is not an
absolute HTTP(S) URL, or that has user info, a query or a fragment.

The `/health` and `/alive` endpoints exist only in the Development environment, so use TCP probes
on port 8080 in production.

## vpole-console

The console is a static application. nginx serves it on port 8080 as an unprivileged user, and the
root file system can be read-only when `/tmp` is writable.

At start-up the container writes `/config.js` from these variables, so one image serves any domain:

| Variable                   | Default                 | Meaning                                                    |
| -------------------------- | ----------------------- | ---------------------------------------------------------- |
| `VPOLE_API_BASE_URL`       | empty                   | API origin. Empty means the console's own origin.          |
| `VPOLE_KEYCLOAK_URL`       | none, required          | Keycloak base URL, for example `https://auth.example.com`. |
| `VPOLE_KEYCLOAK_REALM`     | `pole.control-plane`    | Realm of the control plane.                                |
| `VPOLE_KEYCLOAK_CLIENT_ID` | `pole.control-plane.ui` | Public client of the console.                              |
| `VPOLE_REALTIME_ENABLED`   | `true`                  | `false` turns off the realtime connection.                 |

With the default empty `VPOLE_API_BASE_URL`, route the API to `vpole-server` on the console's
origin: `/api`, which includes the realtime hub, `/.well-known/pole-cli` and, with Private Access,
`/private-access/streams` (a WebSocket per `pole forward` connection) go to the server port 8080,
everything else to the console. The API then needs no CORS configuration. The console
answers `/.well-known/` paths with 404, so a missing route fails visibly. `/healthz` answers the
console's probes.

The Keycloak client `pole.control-plane.ui` must list the console origin in its web origins and every
path of that origin, such as `https://console.example.com/*`, in its redirect URIs. Sign-in returns to
the requested page, and signing out returns to `/signed-out`.

In development the console keeps using the build-time `VITE_*` variables that Aspire supplies:
`public/config.js` is empty there. See `src/api/frontend/src/config/consoleConfig.ts`.

## Building locally

Build from the repository root, so the build sees `global.json`, `NuGet.Config` and the central
package versions:

```sh
docker build -f src/api/Pole.Server/Dockerfile -t vpole-server .
docker build -f src/api/frontend/Dockerfile -t vpole-console .
```
