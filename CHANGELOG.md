# Changelog

All notable changes to the Queuey .NET packages and the `queuey` CLI are in this file, newest first. The format is
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the packages follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html) from 1.0.0, as the README's stability rule describes.

## [1.0.1] - 2026-12-17

**Upgrade the Queuey CLI to 1.0.1 before upgrading the server. The 1.0.0 CLI cannot complete the upgrade and will stop partway through.**

Every package is 1.0.1 and is released together with the others. The libraries' code is unchanged from 1.0.0; the
changes are in the `queuey` CLI, in `Queuey.Server.Hosting` and in what the packages are built with.

### Added

- `queuey server init` and `queuey server upgrade` ask you to accept the Queuey Self-Hosted License Terms when the
  version's package requires them (its `terms-version` file names the version, such as `selfhost-1.0`), before they
  change anything. Only typing `accept` accepts them; anything else leaves no installation, or upgrades nothing. Without a
  terminal, `--accept-terms <version>` must name the version the package requires. The acceptance is the line
  `QUEUEY_ACCEPT_TERMS=<version>` in `.env` (in quotes or not), which `upgrade` writes, with the comment `init` writes,
  before it replaces `compose.yaml`. A package without `terms-version` (1.0.0) is from before the terms and is not set
  up as a new installation, by `init` or `QueueyServer.EnsureRunningAsync`; an installation made from one still starts,
  and upgrades after asking. When `.env` does not accept the version the package requires, or `QUEUEY_ACCEPT_TERMS` in
  the environment is another version, `start`, `upgrade` and `EnsureRunningAsync` run no `docker compose` command
  against the installation and say so. `stop` still stops the installation when `.env` names its Compose project, and
  `stop --delete-data` deletes the data without the terms accepted, accepting nothing and leaving `.env` as it is.
  `status` still shows the installation and says the terms are not
  accepted. When `setup`, `migrate` or the server refuses to start because the terms are not
  accepted (exit code 5), or Compose cannot read the folder for want of the line, `queuey server` says so and names the
  line; when `migrate plan` refuses during `upgrade`, it also says where the backup it took is. `queuey server status`
  and `license install` show the accepted version and when, as the server does.
  `QueueyServer.EnsureRunningAsync` cannot ask: for a version that requires the terms, it throws, writes nothing and starts
  no server until `queuey server init` has set the installation up.
- `queuey server init` asks for your email at a terminal when `--email` is not given; Enter takes
  `developer@queuey.localhost`. Without a terminal it asks nothing, as before.
- The first `queuey server start` asks for your password at a terminal, twice and hidden. A password you choose is kept
  nowhere: `developer.json` then has your email and Keycloak subject only. Enter, or no terminal, gives a generated
  password, kept in `developer.json` as before. A password Keycloak's policy refuses is shown with Keycloak's reason, and
  asked for again.
- `queuey server start` makes the installation's key at the first start, as `Queuey.Server.Hosting` does, and reuses it
  while it works, so later starts need no password. It publishes events, changes the workspace's queues, including where
  they deliver, can listen to them, and manages the workspace's streams, packages and integrations. It cannot list or
  search stored events; commands that do, need `queuey login`. A key the API refuses (401), or whose workspace is gone (404), is replaced by signing in: with the
  generated password, or by asking for the chosen one at a terminal; without a terminal, start fails and says what to do.
  The replacement is noted, with a reminder to revoke the old key in the console. A key the API knows and forbids (403),
  as when someone narrowed it, is kept: start skips the test delivery and says what to do, and
  `QueueyServer.EnsureRunningAsync` throws with the same. A frozen installation makes no new key, and start says so and
  exits 0.
- `queuey server license` without a subcommand shows what the installation's license entitles it to, in the lines
  `queuey server status` shows the license with: `License entitlement:` and the plan, the volume over 30 days and the
  activation code. The command counts the volume itself, so its first line does not say whether the running server is
  frozen. When a volume is counted against a limit, the line after the volume says that usage was counted just now and
  that the running server may still be frozen until its next daily count. `--json` gives the server's object as
  `license`. It used to be a usage error.
- `queuey server key` gives the installation's key by the rule `queuey keys mint` follows: `--write <file>` (or
  `user-secrets`) writes it with the addresses, the workspace and the account, `--show-secret` prints it, and without
  either no secret is printed. `--json` too. A `QUEUEY_API_KEY` that was there before is named, masked, as
  `queuey keys mint` does.
- `queuey server start` writes the CLI profile `local` for the installation in `~/.queuey/server` (its API and ingress,
  workspace and account, in `~/.queuey/config.json`). When the installation's sign-in service is on, the profile has no
  key: `queuey login --profile local`, approved once in the browser, makes `queuey --profile local …` work as you. A key
  already in the profile is left there, and start says that it wins over a login and how to remove it. Without the
  sign-in service the profile gets the installation's key, so `queuey --profile local …` works right after start; a key
  the person put there is left as it is, and only the installation's previous key is replaced. A profile `local` without
  a key gets none while this machine has a login for the installation, since the key would win over it. A key someone
  narrowed is not written to the profile. A profile `local` that names another API host is left as it
  is. Start says each time what it did, and what to do.
- `queuey server start` ends with three lines: `CLI:` (how to use the CLI), `App:` (how an app gets the installation's
  key) and `MCP:` (the address to add to an AI client; MCP is how AI clients connect to Queuey). The console's address
  and who signs in are printed before the test delivery. The MCP line has no key when the installation's sign-in service
  answers `/.well-known/oauth-authorization-server`, and sends `X-Api-Key` otherwise. The key itself is never in the
  text. `queuey server status` shows the MCP address and who signs in.

### Changed

- The test delivery in `queuey server start` runs with the installation's key instead of signing in as you, so it runs
  on every start, whichever password you have. It finds and makes the queue `server-test` in the key's workspace, and
  no longer reads the event's status back, which the key may not fetch from the API: the receiver getting the event with
  the test's nonce is the proof. When `server-test` is there only archived, or the key was narrowed, the
  test is skipped and says why. For an archived `server-test` it says to restore the queue in the console and run the
  command again.
- `queuey server init` sets up Queuey 1.0.1 when `--version` is not given. The READMEs' examples for
  `QueueyServerOptions` and `AddQueuey` name 1.0.1 too.
- The CLI README's license section names the activation link in the installation's console, describes Free,
  Registered and Unlimited in short, and shows the install command. A new section covers backup and restore of a CLI
  installation with the package's own backup and restore services.
- `queuey server license install` says that the server takes the file into use within about a minute, without a
  restart.
- An error from a local installation's API carries the API's status and error code. With `--json` they are in `status`
  and `code`, where `code` was `queuey_error` before.

### Fixed

- `queuey server license install` explains a refused file by the file alone. On an installation that had received more
  than Free covers, the refusal began with the volume ("The installation received 8,676 events in the last 30 days, and
  Free covers 5,000.") before the real reason, which read as if the installation were frozen. It now gives the server's
  `fileReason` when the server has one (1.0.1), in the message and in `--json`; with an older server it says what it
  said before.
- `Queuey.Server.Hosting` reused the key in `app-key.json` without checking it, so a key that had been revoked in the
  console was handed to the app. The key is now checked against the API with itself, in its own workspace, and replaced
  when it is refused or its workspace is gone. `app-key.json` and the other private files are written whole, to a new
  file that is then moved over the old one.
- `queuey server start` left the queue `server-test` delivering to the test's receiver, which stops with the test, so
  events sent to the queue later were held for a receiver that never answers. The queue is now set to deliver at each
  test and to log only once the receiver has the test event. A test that fails leaves it delivering.
- `queuey server start` and `queuey server upgrade` ended with an error on a frozen installation, although the
  installation ran: a frozen installation refuses the change that sets the queue to deliver. The test delivery is now
  skipped there, the command says so and points to `queuey server license`, and it exits 0.
- `queuey server stop --delete-data` checked only that no other folder's containers were in the Compose project, but it
  deletes volumes. With `COMPOSE_PROJECT_NAME` set to another project in the shell, and that project's containers gone
  but its volumes kept, it deleted the other project's volumes and said the data was deleted. It now stops nothing,
  deletes nothing and says why when `COMPOSE_ENV_FILES` is set in the environment, or `COMPOSE_FILE` there differs from
  `.env`; when `.env` does not name the Compose project (`COMPOSE_PROJECT_NAME`, also as `export COMPOSE_PROJECT_NAME=…`),
  as in a folder set up by hand, since which volumes are the installation's cannot be determined then (`init` has
  written the name since 1.0.0); when Compose reads the folder as another project than `.env` names; and when a volume
  it would remove is not named after that project. External volumes are not removed, and are not checked. It also
  refuses when the folder has containers in another Compose project than the one `.env` names, as when the
  installation was started with another `COMPOSE_PROJECT_NAME` in the environment.
- `queuey server stop --delete-data` said the data was deleted when none of the installation's volumes were there, as
  when Compose read the folder as another project than the installation ran as. It now checks which volumes are there
  before `docker compose down`. When none is, it still runs `down`, says that no data was deleted, keeps
  `developer.json` and `app-key.json`, and exits with 0. When it cannot check, it stops and deletes nothing.
- `queuey server stop --delete-data` said the data was deleted, and deleted `developer.json` and `app-key.json`, whenever
  `docker compose down --volumes` ended with 0, which it also does when a volume another container uses is left. It now
  checks that the installation's volumes are gone first. When one is left, it names what is left, keeps the two files
  and exits with an error. When it cannot check, it says so, keeps the two files and exits with an error.
- `queuey server start` and `upgrade`, and `QueueyServer.EnsureRunningAsync`, used another Compose project when
  `COMPOSE_PROJECT_NAME` in the environment named one, so they could start containers on that project's volumes. In a
  folder whose `.env` names its project, as `init` writes it, they now start nothing and say why when Compose reads the
  folder as another project, or when `COMPOSE_FILE` in the environment differs from `.env`. A folder set up by hand,
  without the name in `.env`, still takes it from the environment.

### Security

- The CLI ships `Microsoft.AspNetCore.SignalR.Client` 8.0.34 (8.0.11 before), which brings
  `Microsoft.AspNetCore.SignalR.Common` past GHSA-334f-vvp4-7g6p.
- The packages no longer reference `Microsoft.SourceLink.GitHub` 8.0.0, whose `Microsoft.Build.Tasks.Git` has
  GHSA-23fw-v26w-5fgq. SourceLink comes from the .NET SDK instead. It was a build-time reference only: the packages
  still name the repository and the commit, and the symbols still map to the source.

## [1.0.0] - 2026-12-02

The first stable release. Every package is 1.0.0 and is released together with the others:

- **Queuey.Client**: publish events to Queuey's ingress, signed with the workspace's key, and verify the signature on
  Queuey's deliveries. `netstandard2.0` and `net8.0`.
- **Queuey.Client.Waas**: declare queues and streams in code, apply a `queuey.deploy.json`, and manage a workspace's
  queues, credentials and integrations through Queuey's API. `netstandard2.0` and `net8.0`.
- **Queuey.Edge**: durable local publishing for machines with an unreliable uplink. An event is on disk before
  `PublishAsync` returns, and Edge delivers it to Queuey when it can.
- **Queuey.Edge.Mqtt**: an MQTT source for Edge, which takes messages from a local broker into the Edge spool.
- **Queuey.Server.Hosting**: runs a self-hosted Queuey on this machine for local development, and gives an app its
  addresses and a key.
- **Queuey.Aspire.Hosting**: the same self-hosted Queuey as a resource in an Aspire AppHost.
- **Queuey.Cli**: the `queuey` tool, as a .NET tool and as a self-contained binary per platform.

### Added

- `queuey server` runs a self-hosted Queuey on this machine with Docker Compose: `init`, `start`, `status`, `logs`,
  `stop`, `upgrade` and `license install`. `init` sets up Queuey 1.0.0 unless `--version` names another pinned
  version; `upgrade` always takes `--version`. `start` waits until every service is healthy and proves the
  installation with a test delivery to a receiver on this machine.
- `queuey server status` shows the installation's license as the server judges it, the events received against what
  the license covers, and the activation code.
- `queuey server license install <file>` installs a license file only after the running server has accepted it for
  this installation; any other file leaves the current license as it was.
- Queuey.Server.Hosting: `QueueyServer.EnsureRunningAsync` starts the installation `queuey server` uses and returns
  the addresses and a key for Queuey.Client.
- Queuey.Aspire.Hosting: `builder.AddQueuey("queuey", "1.0.0")` and `WithReference(queuey)`.
- Each library package lists its public API in `PublicAPI.Shipped.txt`, and the build fails when the code differs from
  it.
- `samples/edge-docker`: `run-faults.sh` crashes Edge with a backlog, recreates its container and kills the broker,
  and counts what each one lost.

### Changed

- The packages are stable versions on NuGet. `--prerelease` is no longer needed in `dotnet add package` or
  `dotnet tool install`.
- Queuey.Client.Waas: `CredentialResult`'s properties are `init`, as every other result type's are.
- A Queuey package depends on the other Queuey packages at exactly its own version. Mixing versions in one project is
  refused when the packages are restored, instead of failing when the app runs.

### Removed

These were public in 0.1.0-preview.14 and are internal from 1.0.0. They are how the packages work inside, not
something an application calls; code that used them no longer compiles.

- Queuey.Edge: `IEventSpool`, `SqliteEventSpool`, `SpoolAccept`, `ClaimedEvent`, `SpoolStats`, `EventEnvelope`,
  `SpoolPayloadProtection`, `ITransferChannel`, `TransferAttempt`, `CloudAck`, `ITransferOutcomeClassifier`,
  `TransferOutcome`, `TransferEvidence`, `IEdgeClock`, `EdgeNodeIdentity`, `EdgeMetaKeys`, `EdgeHealthReport`,
  `EdgeHealthReportFailure` and `EdgeHealthReportIntake`. Encrypting the spool is still
  `EdgeStorageOptions.PayloadKey` or `QUEUEY_SPOOL_KEY`.
- Queuey.Edge.Mqtt: `MqttTopics`, `MqttRoute.ParseMany`, `MqttSourceOptions.ParseRetained`, and the `MqttSource`
  constructor that takes the spool and the node's identity. `AddQueueyEdgeMqttSource` and the other two constructors
  are unchanged.
- Queuey.Client: `QueueyJson`.
- Queuey.Client.Waas: `CanonicalJson`, `DeploymentPlanHash`, `DeploymentDestinations` and `QueueCodeWriter`. The
  checks and the code behind them are unchanged: `apply` still refuses a delivery destination on this machine or a
  private network that Queuey's delivery cannot reach, and `queuey pull --emit-code` still writes the queue
  declarations.

[1.0.1]: https://github.com/Queuey-AI/queuey-client/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/Queuey-AI/queuey-client/compare/v0.1.0-preview.14...v1.0.0
