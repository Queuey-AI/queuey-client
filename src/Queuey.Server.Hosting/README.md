# Queuey.Server.Hosting

Runs a self-hosted Queuey on this machine for local development, and gives your app what Queuey.Client needs to use it.

```csharp
using Queuey.Server.Hosting;

QueueyServerConnection queuey = await QueueyServer.EnsureRunningAsync(new QueueyServerOptions("1.0.1"));

foreach (var (name, value) in queuey.ToEnvironment())
    Environment.SetEnvironmentVariable(name, value);   // QUEUEY_API_BASE, QUEUEY_INGRESS_BASE, QUEUEY_API_KEY, …
```

It is the installation `queuey server` makes and runs (the [Queuey CLI](https://www.nuget.org/packages/Queuey.Cli)), with the
same folder (`~/.queuey/server`, or `QUEUEY_SERVER_DIR`) and the same defaults:

- **The first call** copies the Compose package out of Queuey's image for the version you pin
  (`ghcr.io/queuey-ai/server:<version>`, pulled from GitHub's container registry), starts it with Docker Compose and waits
  until it is healthy. It creates you in the bundled Keycloak (the password is in `developer.json` in the folder, unless
  you chose it at the first `queuey server start` in a terminal), your account and workspace, and the installation's key
  for that workspace. It publishes events, changes the workspace's queues, including where they deliver, can listen to
  them, and manages the workspace's streams, packages and integrations. It cannot list or search stored events; commands
  that do, need `queuey login`.
- **Later calls** start it if it is stopped and return the same addresses and key, checked against the API with the key
  itself, in its own workspace. A key the API refuses, or whose workspace is gone, is replaced by signing in as you, and
  `Log` says so. A key someone narrowed is kept: the call throws and says what to do. They never change the
  version: upgrading is `queuey server upgrade --version <v>`, which takes a backup first.
- **The Queuey Self-Hosted License Terms** are accepted by a person, and this package does not ask. For a version whose
  package requires them, set the installation up once with `queuey server init --version <version>`, which asks; the
  first call then starts it. Without that, the first call throws, writes nothing and starts no server. A version from
  before the terms (no `terms-version` in its package, such as 1.0.0) is not set up as a new installation; a folder made
  from one still starts. When `.env` does not accept the version the package requires, or `QUEUEY_ACCEPT_TERMS` in the
  process's environment is another version, the call throws before any `docker compose` command against the
  installation, so what runs is left as it is.
- **A password you chose** is not in `developer.json`. The key works without it; should the key need replacing, the call
  fails and says what to do (`queuey server start` in a terminal asks for the password).
- Everything listens on 127.0.0.1. An app in a container gets the addresses as `host.docker.internal` with
  `ToEnvironment(fromContainer: true)`. Docker Desktop forwards that; a Linux host does not yet.

It needs Docker with Compose v2. It builds nothing, and nothing runs on restore or build: only a call to
`EnsureRunningAsync` starts anything. It contains no Queuey server code.

For an Aspire AppHost, use [Queuey.Aspire.Hosting](https://www.nuget.org/packages/Queuey.Aspire.Hosting).

The package is MIT. The images it runs are Queuey's, under Queuey's own terms; see LICENSE.
