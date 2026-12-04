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
queuey server init                       # Queuey 1.0.0's package, in ~/.queuey/server
queuey server start                      # waits until it is healthy, then a test delivery (queue server-test, log only after)
queuey server status                     # services, then the license and the activation code
queuey server logs server --follow
queuey server stop                       # keeps the data
queuey server upgrade --version <newer>  # backup, new package, migrate plan, start
queuey server license install <file>     # the server checks it, then it is the installation's license
```

`init` sets up the server version this CLI was released with (1.0.0); `--version <v>`
sets up another pinned version instead. `upgrade` always takes `--version`: it never
picks a version by itself.

The package comes out of the server image for the version
(`ghcr.io/queuey-ai/server:<version>`, on GitHub's container registry), so it
is always the one that version was released with; the folder is the package's own, and
`docker compose` in it does the same as `queuey server`. The first `start`
creates you in Keycloak with a generated password (in `developer.json` in the
folder) and makes you the installation's owner. Then it sends one event in
through the ingress and checks that a receiver on this machine gets it.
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
the installation or buy a license with. `--json` carries the server's own
license object as `license`. A server from before the license command, or one
that is not running, shows the services as before and says why there is no
license; the license never changes the exit code.

`queuey server license install <file>` installs the license file you download
from the Self-hosted tab in the Queuey console. The running server judges it
first, and only a license it accepts for this installation replaces
`license/queuey.license` in the folder; anything else leaves the current
license as it was and says why. A license that is accepted but leaves the
installation in grace or frozen is installed, and the output says so. The
server takes it into use within a couple of minutes, without a restart.
Renewing is done in the console; install the new file the same way.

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
