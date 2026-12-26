# Pole Private Access CLI

The CLI discovers the public OIDC issuer and client ID from the selected Pole server, then signs in with Authorization
Code + PKCE (S256) in the system browser. It never collects identity-provider or database passwords. The callback is
fixed at `http://127.0.0.1:48763/callback`; register that exact URI in the public CLI OIDC client.

Sign in to a Pole installation and connect. With one tenant and one Private Access grant this is all:

```sh
pole login --server https://pole.example
pole forward
```

## Tenants

```sh
pole tenant list
pole tenant select          # offers a list
pole tenant select Acme
pole status
```

`login` and `forward` ask for a tenant when several are available and none is selected. `forward` saves the answer
when it starts to listen. If the saved tenant is no longer available, `forward` asks again and never takes another one
by itself.

## Resources

```sh
pole forward                                        # offers what you can reach in the tenant
pole forward postgres/orders
pole forward webservice/shop --endpoint http --local-port 16379
```

A resource is named by its short kind (`postgres`, `redis`, `seaweedfs` or `webservice`) and its name. `--endpoint`
accepts the name or the ID of an endpoint and is needed only when several are granted. When several of your grants open
the same endpoint, the CLI uses the one that expires last. `--local-port` defaults to `0`, which asks the operating
system for a free port.

The CLI prints the tenant, the resource and the endpoint, and then listens only on `127.0.0.1`. When the server refuses
a connection later, for example because the grant was revoked, the CLI closes that connection and says so. Database
credentials remain the responsibility of the database client.

## Names, IDs and scripts

The CLI prints names. An ID follows a name only when the name is not enough: another name looks the same
(ignoring case, spaces and invisible characters), the name contains characters that cannot be printed, or it is the ID
of another tenant. Characters that control the terminal, its text direction or its lines are printed as `?`.

| Situation                          | In a terminal                        | Without a terminal                               |
| ---------------------------------- | ------------------------------------ | ------------------------------------------------ |
| One possible choice                | It is used                           | It is used                                       |
| Several choices                    | A numbered list; type the number     | The list and a hint, exit code 1; never a prompt |
| Several tenants with the same name | The list with IDs; type the number   | `pole tenant select --id <id>`                   |
| `login` with several tenants       | The list; the sign-in is kept anyway | The list, exit code 0, because you are signed in |

"In a terminal" means that both input and error output are a terminal. Lists and questions go to the error output, and
results go to the output. Exit code 2 means wrong arguments.

A tenant ID is also accepted by `pole tenant select <id>`. When it is the name of another tenant as well, that command
lists both; `--id` is always exact. `--deployment <id>` limits `forward` to one deployment.

`pole forward` without a resource needs a server that returns names. With an older one it asks you to run
`pole forward <kind>/<name>`.

## Sign-out and saved data

`pole logout` removes the saved local token and server profile. It does not revoke the identity-provider browser
session. Tokens are saved below the current user's data directory (`%LOCALAPPDATA%\\Pole\\cli` on Windows or
`$XDG_DATA_HOME/pole/cli` on Unix, defaulting to `~/.local/share/pole/cli`). The CLI restricts the directory and files
to the current user and rejects links/reparse points. Active tenant context is stored per server and OIDC account
subject. Forwarding can refresh a token silently but never opens the browser; if refresh has expired, run `pole login`.
