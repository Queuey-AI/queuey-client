# Queuey.Cli

The `queuey` command-line tool for [Queuey](https://queuey.ai) — the deploy-time
and debugging half of the SDK. Everything the client libraries do from inside
your app, this does from a pipeline or a terminal.

```bash
dotnet tool install -g Queuey.Cli
queuey advise          # reads the repository and says how Queuey belongs in it; changes nothing
queuey advise --intent flow.json --json   # from what you want to a deployment file and a code plan
```

No .NET on the machine? Every release also ships the tool as one self-contained
file per platform — `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64` and
`win-x64` — on the [releases page](https://github.com/Queuey-AI/queuey-client/releases/latest).
It needs no runtime:

```bash
curl -fsSL https://github.com/Queuey-AI/queuey-client/releases/latest/download/queuey-linux-x64.tar.gz | tar -xz
./queuey --version
```

The binary carries SQLite's native library, which `queuey edge` needs, and
unpacks it at every start under `~/.net` (`%TEMP%\.net` on Windows). An account
without a home it can write to, such as a system user or a container user, sets
`DOTNET_BUNDLE_EXTRACT_BASE_DIR` to a directory of its own; the
[Edge runbook](https://github.com/Queuey-AI/queuey-client/blob/main/docs/edge-operations.md)
shows it for systemd.

## What it is for

Three jobs, in the order most people meet them:

```bash
# 1. Converge Queuey from your code or a committed file — the deploy step
queuey sync   --assembly bin/Release/net8.0/App.dll
queuey apply  --file queuey.deploy.json --check     # the CI drift gate
queuey publish orders --data '{"orderId":"A-1"}' --idempotency-key order-A-1   # prints evt_…
queuey verify orders --event evt_…                  # did the event you published arrive?

# 2. Receive real webhooks on your laptop, without exposing a port
queuey listen --queue <name> --forward-to http://localhost:5000

# 3. Publish, inspect, operate
queuey publish order-events --event order.created --data '{"orderId":"A-1"}'
queuey events get evt_… --queue orders              # its status and attempts, as Queuey serves them
queuey metrics que_… ; queuey issues ten_… ; queuey edge status
```

`queuey --help` lists every command. Each one that reports takes `--json` —
errors included, as JSON on stdout — so the tool composes into scripts rather
than only into human eyes. An option a command does not take fails it with
exit 2 and the list of options it does take, instead of being ignored.

## Log in

```bash
queuey login --profile dev
```

It prints a link and a code: open the link, check the code, and approve it in
the Queuey console. No key to copy. In a terminal it opens the browser and
waits; without one (an agent) it prints the link and exits `5`, and
`queuey login --wait` finishes once the link is approved. Every command without
an API key then uses the login. `queuey logout` ends it. Publishing to the
ingress still needs a key.

## Run Queuey on your own machine

`queuey server` runs a self-hosted Queuey with Docker Compose: the server,
the console, PostgreSQL, Redis and a Keycloak to sign in with, for this
machine only.

```bash
queuey server init                       # Queuey 1.0.1's package, in ~/.queuey/server
queuey server start                      # waits until it is healthy, then a test delivery (queue server-test, log only after)
queuey login --profile local             # once, when the installation's sign-in service is on (see below)
queuey --profile local whoami            # the CLI profile start wrote for this installation
queuey server key --write .env           # the installation's key, where an app reads it (or user-secrets; --show-secret prints it)
queuey server status                     # services, then the license and the activation code
queuey server logs server --follow
queuey server stop                       # keeps the data
queuey server upgrade --version <newer>  # backup, new package, migrate plan, start
queuey server license                    # the license, the volume over 30 days and the activation code
queuey server license install <file>     # the server checks it, then it is the installation's license
```

`init` sets up the server version this CLI was released with (1.0.1); `--version <v>`
sets up another pinned version instead. `upgrade` always takes `--version`: it never
picks a version by itself. Upgrade the Queuey CLI to 1.0.1 before upgrading the server.
The 1.0.0 CLI cannot complete the upgrade and will stop partway through.

The package comes out of the server image for the version
(`ghcr.io/queuey-ai/server:<version>`, on GitHub's container registry), so it
is always the one that version was released with; the folder is the package's own, and
`docker compose` in it does the same as `queuey server`. When the package requires
[the terms](#the-terms), `init` asks you to accept them first. At a terminal it then
asks for your email (Enter takes `developer@queuey.localhost`).

`start` does this:

1. Starts the installation and waits until it is healthy, then prints its addresses.
2. The first time, creates you in Keycloak and makes you the installation's owner. At a
   terminal it asks for your password, twice and hidden; a password you choose is kept
   nowhere. Enter, or no terminal, gives a generated one, kept in `developer.json` in the
   folder. It prints who signs in to the console.
3. The first time, makes the installation's key for your workspace, kept in
   `app-key.json`; later starts reuse it without your password. It publishes events,
   changes the workspace's queues, including where they deliver, can listen to them, and
   manages the workspace's streams, packages and integrations. It cannot list or search
   stored events; commands that do, need `queuey login`.
   A key the API refuses, or whose workspace is gone, is replaced, and `start` says so. A
   key someone narrowed is kept as it is.
4. With that key, sends one event in through the ingress and checks that a receiver on
   this machine gets it (`--no-test` skips it).
5. Ends with three lines: `CLI:` (how to use the CLI), `App:` (how an app gets the
   installation's key) and `MCP:` (the address to add to an AI client; MCP is how AI
   clients connect to Queuey). The MCP line has no key when the installation's sign-in
   service is on, and sends `X-Api-Key` otherwise. The key is never printed unless you
   ask with `--show-secret`.

For the installation in `~/.queuey/server`, `start` writes the CLI profile `local`: the
addresses, the workspace and the account. When the installation's sign-in service is on,
the profile has no key: run `queuey login --profile local` once, approve it in the
browser, and `queuey --profile local …` works as you. A key already in the profile stays,
since a key wins over a login, and `start` says how to remove it. Without the sign-in
service the profile has the installation's key, and `queuey --profile local …` works at
once; a key you put there yourself is left alone. A `local` without a key gets none while
you have a login for the installation, since the key would win over it, and a key someone
narrowed is not written to it. A `local` that names another host is left alone too.

Deliveries reach your own receivers as `http://host.docker.internal:<port>`. On Linux
with Docker Engine that name is the Docker bridge's address on this machine (often
`172.17.0.1`), so a receiver must listen on that address or on all interfaces, not on
`127.0.0.1` alone. Docker Desktop forwards it to `127.0.0.1` on every system.
Every address is 127.0.0.1, and every port listens there only; the folder
has a Compose project of its own, so another installation is never touched. `queuey server stop --delete-data`
deletes the data, and asks first.

`queuey server status` also shows the license as the server judges it: the
plan, whether the installation is in grace or frozen, the events it received
over 30 days against what the plan covers, and the activation code to register
the installation or buy a license with. A server that recorded the
installation's acceptance of the terms adds the version and when it was
accepted. `--json` carries the server's own license object as `license`. A server from before the license command, or one
that is not running, shows the services as before and says why there is no
license; the license never changes the exit code.

`queuey server license` alone shows what the license entitles the installation
to (`License entitlement: Free`), the volume over 30 days and the activation
code, without the services. The command counts the volume when you ask; the
running server counts once a day and freezes or unfreezes the installation
then. So the first line does not say whether the running server is frozen, and
the line after the volume says that it may still be frozen until its next
daily count. A server that is not running, or a license that cannot be read,
is an error here.

### The terms

Queuey Self-Hosted is licensed under the Queuey Self-Hosted License Terms, at
[queuey.ai/legal/self-hosted](https://queuey.ai/legal/self-hosted). A package that
requires them names the version in its `terms-version` file, such as `selfhost-1.0`,
and its server does not start until `.env` accepts that version. `init` asks before it
writes anything:

```text
Queuey Self-Hosted is licensed under the Queuey Self-Hosted License Terms, version selfhost-1.0:
  https://queuey.ai/legal/self-hosted
Type accept to accept them for this installation:
```

Only the word `accept` accepts them. Enter alone, or anything else, stops init with
"Queuey Self-Hosted License Terms (selfhost-1.0) were not accepted. Queuey was not set
up." and says how to accept them.
Accepted, `.env` gets `QUEUEY_ACCEPT_TERMS=selfhost-1.0`, and the installation records
the acceptance in its own database the first time it starts: its id, the version and
the time in UTC. Nothing is sent to Queuey. `queuey server status` shows the version
and when it was accepted.

Without a terminal (CI, a script), `--accept-terms <version>` accepts them, and must
name the version the package requires:

```bash
queuey server init --accept-terms selfhost-1.0
```

Without it, `init` does not complete. A lock file may remain in the user's home
directory. `init` says which version to give:

```text
Queuey Self-Hosted License Terms (selfhost-1.0) have not been accepted. Read them at https://queuey.ai/legal/self-hosted, then run the command again with --accept-terms selfhost-1.0. Queuey was not set up.
```

With another version, it fails and names the version the package requires. `upgrade`
does the same when the new version requires terms `.env` does not accept yet. It asks
before the backup:

```text
Before upgrading this installation, read the Queuey Self-Hosted License Terms (selfhost-1.0):
https://queuey.ai/legal/self-hosted
To accept these terms and continue, type accept:
```

Only `accept` continues, or `--accept-terms` without a terminal, and a no changes
nothing. It writes the line to `.env` before it replaces `compose.yaml`, since Compose
cannot read the new one without it. The line is written with the comment `init` writes
above it, and `QUEUEY_ACCEPT_TERMS="selfhost-1.0"` in quotes counts as the same version.

A package without `terms-version`, such as 1.0.0's, was released before the terms, and
`init` does not set it up as a new installation (nor does `Queuey.Server.Hosting`). An
installation made from one still starts, and upgrades to a version with the terms after
asking.

When `.env` does not accept the version of the terms the package requires, or
`QUEUEY_ACCEPT_TERMS` in the environment is another version (Compose uses it before
`.env`), `start` and `upgrade` run no `docker compose` command against the installation,
say so, name what to set, and exit with 3. What already runs is left as it is. `stop`
still stops the installation when `.env` names its Compose project, as `init` writes it,
and `stop --delete-data` deletes the data without the terms accepted. It gives Compose
`QUEUEY_ACCEPT_TERMS` in the environment of its own calls only, with a value that is no
version of the terms, so Compose can read the folder; `.env` is not changed, and nothing
is accepted. `status` still shows the installation,
with a line that says the terms are not accepted. When `setup`,
`migrate` or the server refuses to start because the Queuey Self-Hosted License Terms are
not accepted (their exit code 5), `start` and `upgrade` say so and name the line `.env`
needs, and exit with 3.

### The license

Self-hosted Queuey comes in three editions:

- **Free** needs no license file and no account. It has a volume limit.
- **Registered** is free with a Queuey account. It covers more volume, one
  year at a time, and is renewed at no cost.
- **Unlimited** is a paid yearly subscription per installation, with no
  volume limit.

The limits and the price are on [queuey.ai/self-hosted](https://queuey.ai/self-hosted).

The license file comes from Queuey, with the installation's activation code
(`QY1.…`). The license page of the installation's console shows the code to
an owner, with a link to `https://app.queuey.ai/activate` that has the code
filled in, and `queuey server status` prints it. On `/activate` you sign in,
register the installation or buy Unlimited, and download `queuey.license`.
The Self-hosted tab in the Queuey console does the same with the code pasted
in, and is where a license is renewed and its file downloaded again.

Install the file in the installation with:

```bash
queuey server license install ./queuey.license
```

The running server judges it first, and only a license it accepts for this
installation replaces `license/queuey.license` in the folder; anything else
leaves the current license as it was and says why. A license that is accepted
but leaves the installation in grace or frozen is installed, and the output
says so. The server takes it into use within about a minute, without a
restart. Install a renewed license's file the same way.

### Backup and restore

`queuey server` has no backup or restore command. The package in the folder
has `backup` and `restore` services for `docker compose`, and
`queuey server upgrade` runs the same backup before it changes anything. To
take a backup while the installation runs, in the folder `queuey server init`
set up (`~/.queuey/server` by default):

```bash
docker compose run --rm backup
```

It writes `backups/queuey-backup-<time>.tar` with every database, the
`secrets` volume, and the folder's `.env`, `queuey.json`, `oidc-client-secret`
and license. The archive holds the installation's secrets in plain form: keep
it where you keep its passwords, and off this machine. The files the CLI adds
for this machine, such as `compose.override.yaml` and `developer.json`, are
not in it.

A restore goes onto a clean installation of the same Queuey version, with
`docker compose` in the folder, as the Restore section of `README.md` in the
folder describes. `queuey server stop --delete-data` empties this
installation's data for that, and keeps the folder and its configuration.

## Configuration

Connection settings resolve with the precedence **CLI flag > environment
variable > `queuey.json` > default**, and without an API key the login is used:

| Setting | Flag | Environment |
| --- | --- | --- |
| API key | `--api-key` | `QUEUEY_API_KEY` |
| Tenant | `--tenant` | `QUEUEY_TENANT` |
| License | `--license` | `QUEUEY_LICENSE` |
| Environment | `--env` | `QUEUEY_ENV` |

`queuey whoami` prints what actually resolved, with the key masked — the first
thing to run when a command reaches the wrong workspace.

Keep `queuey.json` (which holds your API key) out of version control. The
deployment file `queuey.deploy.json` is the opposite: it carries no secrets,
naming credentials by reference, and is meant to be committed.

## Exit codes

A run that did not fully converge exits non-zero, so a pipeline fails loudly
rather than reporting a green deploy over a half-applied workspace. Applying is
idempotent, so a fixed re-run converges. Exit `5` means a person is needed:
a configuration plan waits for approval in Queuey's inbox and nothing was
applied (`queuey apply --plan plan_…` applies it once approved, and `--wait`
waits), or a login link waits to be approved (`queuey login --wait`).

## More

Full documentation, including the deployment-file format and the `listen`
workflow, is in the [repository README](https://github.com/Queuey-AI/queuey-client#readme).

MIT licensed.
