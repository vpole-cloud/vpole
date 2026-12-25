# Container registries

The ContainerRegistries feature gives each tenant a private project in the platform's Harbor registry for the images
that Pole builds. It owns the project records and the encrypted robot credentials that push and pull those images.

Harbor is the only supported provider. Pole does not install Harbor and has no API for browsing images. Registries and
credentials that users supply for their own images are outside this feature.

## Owned data and tenant boundary

| Collection            | Content                                                               |
| --------------------- | --------------------------------------------------------------------- |
| `RegistryProjects`    | One Harbor project per tenant, with its provisioning state.           |
| `RegistryCredentials` | Two robot credentials per project: `BuildPushPull` and `RuntimePull`. |

Both collections are tenant-owned, and the operations for other features filter by tenant ID. The Harbor connection and
its administrator account are platform-wide settings. The cleanup job and the credential rewrap work across all
tenants.

The Harbor project name is `pole-` followed by a hash of the tenant ID, so it does not reveal the tenant. Robot secrets
are stored with [envelope encryption](../../../docs/envelope-encryption.md) that is bound to the tenant, the credential
and its version.

## API

There are no tenant routes and no tenant permissions. The only route is for platform administrators:

```http
POST /api/v1/platform/encryption/container-registry-credentials/rewrap
```

It moves stored credentials to the active encryption key and writes `pole/registry-credential.rewrap-requested` to the
platform audit log. See [key rotation](../../../docs/envelope-encryption.md#phase-2-activate-and-rewrap) for the
procedure.

## Contracts for other features

The feature publishes no events. Other features call these operations from `ContainerRegistries.Contracts`:

| Operation                      | Consumer                                  | Result                                                    |
| ------------------------------ | ----------------------------------------- | --------------------------------------------------------- |
| `PrepareRegistryBuildPush`     | [SourceBuilds](../SourceBuilds/README.md) | Push target and build credential. Provisions the project. |
| `GetTenantRegistryArtifact`    | [SourceBuilds](../SourceBuilds/README.md) | Digest and size of a pushed image.                        |
| `ResolveRuntimeRegistryAccess` | [WebServices](../WebServices/README.md)   | Pull credential for the image pull secret.                |

Each consumer handles its own side: SourceBuilds runs the build, and WebServices writes the Kubernetes pull secret. The
results contain plaintext secrets, so callers must not store or log them.

## Provisioning lifecycle

The first build of a tenant creates its registry project. Later builds reuse it.

1. Pole records a `Provisioning` state with a unique attempt ID before it calls Harbor.
2. It finds or creates the private Harbor project, then creates two robots: one can push and pull, the other can only
   pull.
3. It records the robot IDs, encrypts both secrets, and stores them together with the `Ready` state in one transaction.

A second request during provisioning or cleanup gets a conflict. After a failure, Pole removes only the robots of that
attempt and keeps the Harbor project. The state then becomes `Failed`, and the next build can start a new attempt.

The Hangfire job `cleanup-container-registry-provisioning` runs every minute. It retries unfinished cleanup and takes
over attempts that have been unfinished for ten minutes. See
[registry provisioning recovery](../../../docs/envelope-encryption.md#registry-provisioning-recovery) for the safety
rules and operator guidance.

When Pole does not know the ID of a robot, the cleanup searches it by name in its Harbor project. Harbor does not list a
project that is gone or that the account cannot see. The cleanup then has nothing to delete and logs that the project was
not found. The prefixes `pole-build-` and `pole-runtime-` are not enough to recognize a leftover robot, because the robots
in use have them too. `ExternalRobotId` in `RegistryCredentials` names the robots in use, but only after provisioning has
finished: do not delete robots by hand while the provisioning or cleanup of their project is unfinished.

## Configuration

Settings are in the `Harbor` section:

| Setting             | Default | Meaning                                                           |
| ------------------- | ------- | ----------------------------------------------------------------- |
| `Enabled`           | `false` | Turns the integration on.                                         |
| `BaseUrl`           | empty   | Absolute HTTP or HTTPS address of the Harbor API.                 |
| `RegistryHost`      | empty   | Registry host in image references, as builds and clusters see it. |
| `Username`          | empty   | Harbor account that can manage projects and robots.               |
| `Password`          | empty   | Password of that account. Keep it out of tracked files.           |
| `RobotDurationDays` | `-1`    | Robot lifetime in days. `-1` means that robots do not expire.     |

The account must see every project that it creates, and be able to list, create and delete robots in them.

If a value is missing or invalid, Pole still starts, but provisioning and image lookup report that the provider is not
configured. For local setup, see [GitHub source build E2E](../../../docs/github-source-build-e2e.md).

## Tests and limitations

- `tests/Pole.Tests.Integration/ContainerRegistries` covers provisioning, cleanup, leases, encryption, rewrap and the
  Harbor client against fake HTTP responses.
- `tests/Pole.Tests.Kubernetes/ContainerRegistries` checks the real Harbor API and a BuildKit push in the
  [full lab](../../../docs/testing.md#harbor-contract-test).
- Pole does not renew robot credentials. With a positive `RobotDurationDays`, builds and pulls stop working when the
  credentials expire.
- Pole does not delete Harbor projects or images, and it has no image retention policy.
