# Git providers

The GitProviders feature connects tenants to their GitHub repositories through a GitHub App. It owns the provider
connections and linked source repositories of each tenant, and it gives source builds and GitOps read access to
repository content.

GitHub is the only supported provider. A **connection** is one GitHub App installation. A **source repository** is a
named link to one repository and branch of a connection, used by source builds. GitOps sources use a connection
directly and do not need a source repository.

## Owned data and tenant boundary

| Collection               | Owner    | Content                                                                      |
| ------------------------ | -------- | ---------------------------------------------------------------------------- |
| `GitProviderConnections` | Tenant   | Installation ID, GitHub account and repository selection.                    |
| `SourceRepositories`     | Tenant   | Connection, external repository ID, branch and display data.                 |
| `GitHubSetupAttempts`    | Tenant   | Unfinished connection setups. They expire after ten minutes.                 |
| `GitHubDeliveryReceipts` | Platform | Webhook delivery ID, payload hash, event type and time, without a tenant ID. |

The GitHub App and its settings are platform-wide. A GitHub installation can belong to only one tenant. Technical names
of connections and source repositories are unique within a tenant and cannot change. The branch and repository of a
source repository cannot change either; link another one instead.

Pole stores no GitHub access tokens. It requests installation tokens with read access to contents only and keeps them
in process memory. It uses the user's OAuth token once, during setup.

## API

Tenant routes require the `X-Pole-Tenant-ID` header:

```http
GET    /api/v1/git-provider-connections
POST   /api/v1/git-provider-connections/github/install
POST   /api/v1/git-provider-connections/github/complete
POST   /api/v1/git-provider-connections/github/authorize
POST   /api/v1/git-provider-connections/github/installations
POST   /api/v1/git-provider-connections/github/connect
DELETE /api/v1/git-provider-connections/{connectionId}
GET    /api/v1/git-provider-connections/{connectionId}/repositories
GET    /api/v1/git-provider-connections/{connectionId}/repositories/{repositoryId}/branches
POST   /api/v1/git-provider-connections/{connectionId}/repositories/{repositoryId}/analysis
POST   /api/v1/git-provider-connections/{connectionId}/repositories/{repositoryId}/links
GET    /api/v1/source-repositories
POST   /api/v1/source-repositories/{id}/reanalyze
DELETE /api/v1/source-repositories/{id}
```

Reads and both analysis routes require `pole/git-providers.read` (Viewer and above). Installing, linking and deleting
require `pole/git-providers.manage` (Admin and above). Both are tenant-wide permissions, so a role in one resource group
does not grant them.

Three GitHub integration routes work without a Pole session: `GET /api/v1/integrations/github/setup-complete`,
`GET /api/v1/integrations/github/oauth-callback` and `POST /api/v1/integrations/github/webhook`. See
[operational access](../../../docs/multitenancy.md#operational-access) for how they are authorized.

## Main flows

**Connect.** The install route returns a GitHub installation link. After the installation, Pole checks that the App can
read contents, then uses GitHub OAuth to check that the user can read every repository of the installation, because the
connection gives the tenant all of them. It then returns to the console with a one-time token in the URL fragment. The
console sends the token to the complete route, and only then does Pole save the connection. Repeating the setup in the
same tenant with the same name refreshes the account data.

The repository check runs only during setup. Repositories added to the installation later become available to the tenant
without a new check.

The complete route accepts the token once, within ten minutes of the start, and only from the user and tenant that
started the setup. That user must still have the manage permission.

**Connect an existing installation.** GitHub does not call back when the App is already installed, so this order starts
with the authorization:

1. The authorize route returns a GitHub address where the user authorizes the App.
2. In the callback, Pole lists the installations that the user can see and checks each of them: it is not suspended,
   the App can read contents, and the user can read every repository. Pole then drops the user's token and returns to
   the console with a one-time setup token in the URL fragment.
3. The installations route returns the checked list. `CheckFailed` means that GitHub gave no usable answer, not that the
   user has no access. The list has up to 100 installations. It shows the number of
   repositories only when the user can read all of them, or when there are none.
4. The connect route takes the chosen installation and the connection name. Pole accepts only an available installation
   of that list and reads it again as the App. If it changed, the user must start again. This check compares the number
   of repositories, so it does not notice when one repository was exchanged for another within the ten minutes.

The rules for the time, the user, the tenant and the permission are the same as for the complete route. A refusal, for
example of a used name, does not spend the setup token. An installation of another tenant looks like any other in the
list and is refused without the name of that tenant. A setup of one order cannot finish through the routes of the other.
The console does not use this order yet.

**Link.** Pole checks that the repository and branch are accessible before it saves the link. The same repository and
branch can be linked only once per connection.

**Analyze.** Analysis suggests build plans from Dockerfiles, .NET projects and `package.json` files. It stores nothing
and does not start a build. Generated Dockerfiles set a numeric non-root user, which
[runtime cells require](../../../docs/workload-placement.md#pod-security). Repositories whose file tree GitHub truncates are rejected.

**Delete.** A connection cannot be deleted while it has source repositories. A source repository cannot be deleted while
a build configuration uses it. The API also refuses to delete a source repository that GitOps manages.

**Push webhook.** Pole verifies the signature, finds the connection by its installation ID, and publishes an event for
a branch push. The event asks GitOps to synchronize matching sources; it never starts a source build. See
[Scheduling and GitHub webhook](../GitOps/README.md#scheduling-and-github-webhook) for delivery rules.

## Contracts and events

- [SourceBuilds](../SourceBuilds/README.md) uses `GitProviders.Contracts` to resolve a branch to a commit, check current
  access, download an archive and fence a source repository in its own transaction.
- [GitOps](../GitOps/README.md) defines `IRepositorySnapshotProvider`, which this feature implements for GitHub. The
  implementation reads only YAML manifests and does not extract the archive to disk.
- This feature also provides the `SourceRepository` declaration kind. The
  [repository contract](../GitOps/docs/repository-contracts.md) describes its fields and rules.

All events go through the outbox, and only this feature consumes them:

| Event                                                   | Effect                                                        |
| ------------------------------------------------------- | ------------------------------------------------------------- |
| `pole.git-providers/v1/repository-push-received`        | Requests a GitOps synchronization through `GitOps.Contracts`. |
| `pole.git-providers/v1/git-provider-connection-changed` | Sends a notification on the tenant realtime topic `git`.      |
| `pole.git-providers/v1/source-repository-changed`       | Sends a notification on the tenant realtime topic `git`.      |

Connecting, linking and deleting are recorded in the tenant [audit log](../Audit/README.md) under
`pole/git-provider-connection` and `pole/source-repository`.

## Configuration

| Setting                                                           | Meaning                                                        |
| ----------------------------------------------------------------- | -------------------------------------------------------------- |
| `GitHubApp:Enabled`                                               | Turns the integration on. Off by default.                      |
| `GitHubApp:ClientId`, `ClientSecret`, `AppSlug`, `PrivateKeyPath` | Identity of the GitHub App. All are required.                  |
| `GitHubApp:PublicBaseUrl`                                         | Public Pole address for GitHub callbacks. Required.            |
| `GitHubApp:FrontendBaseUrl`                                       | Console address to which the setup returns.                    |
| `GitHubApp:ApiBaseUrl`, `WebBaseUrl`, `ApiVersion`                | GitHub addresses and API version. Defaults are for GitHub.com. |
| `GitHubWebhook:Secret`                                            | Webhook secret. Startup fails without it when GitHub is on.    |
| `GitHubRepositoryArchive:*`                                       | Limits for GitOps snapshots, listed below.                     |

The snapshot limits are `MaxCompressedBytes` (100 MiB), `MaxDecompressedBytes` (500 MiB) and `MaxEntries` (50,000).
Keep secrets and the private key out of tracked files.

## Tests and related documentation

- `GitProviders.Tests` covers the GitHub client, setup security, archive reading, analysis and declarations. It also
  runs the client against the installations of the E2E GitHub stub. It needs no infrastructure.
- `tests/Pole.Tests.Integration/GitProviders` covers the API, webhook, outbox, references and GitOps lifecycle.
- `tests/Pole.Tests.E2E` runs the setup flow against a local GitHub stub.
- [GitHub source build E2E](../../../docs/github-source-build-e2e.md) describes a manual check with real GitHub.
