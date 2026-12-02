# Queuey.Client — agent instructions

The official .NET SDK for [Queuey](https://queuey.ai), shipped as seven packages that
are released together under one version: `Queuey.Client` (core: auth + ingress
publish), `Queuey.Client.Waas` (producer control plane — queues, streams, packages,
integrations), `Queuey.Edge` (durable local publishing on unreliable networks),
`Queuey.Edge.Mqtt` (an MQTT source for Edge), `Queuey.Server.Hosting` (a local
self-hosted Queuey for development), `Queuey.Aspire.Hosting` (the same in an Aspire
AppHost), and `Queuey.Cli` (the `queuey` tool). Every package id starts with
`Queuey.`: the release's nuget.org publishing is scoped to `Queuey.*`.

This repo is publishable — everything tracked here is public-facing. Internal
notes, design logs and this repo's agent memory live in the git-ignored
`.internal/`; start at `.internal/agent/INDEX.md`.

General house rules (git discipline, merge mechanics, note keeping) are in
`~/.claude/CLAUDE.md` and are not repeated here.

## Branching — the one deviation from the global rule

**There is no `dev` branch here.** `main` is the integration branch, and feature
branches (`edge/**`, `feat/**`, `fix/**`) open PRs straight into `main`. The rest
of the global flow is unchanged: build → PR → **STOP**.

Edge work is currently a stack (#14 → #15 → #16, plus #17 on `main`). Stacked PRs
carry the global trap: retarget the child before merging and deleting the base,
or GitHub closes the child silently.

## Verify before delivering

```bash
dotnet build Queuey.Client.sln -c Release
dotnet test Queuey.Client.sln -c Release
```

CI (`ci.yml`) builds and tests the **whole solution**, using the .NET 9 SDK, but it
runs **only when Kenneth confirms it** (2026-10-05, the same rule as the backend and
frontend repos): `gh workflow run ci.yml --ref <branch>`, or the `run-tests` label on
the PR. A push or a new PR starts nothing. Verify locally with the commands above,
and when a PR is ready, say so and ask whether CI should run. Libraries target `netstandard2.0;net8.0` (`Queuey.Edge` and the CLI are net8
only); test projects are net9.0. A new project is covered by the gate only once it
joins `Queuey.Client.sln` — adding it there is part of the change, not a follow-up.

## Invariants

- **Dependency-light is the product, not a preference.** The core client is
  `System.Text.Json` + `HttpClient` — no Newtonsoft. `Queuey.Edge` earns
  `Microsoft.Data.Sqlite` because the spool is the feature. Any other new package
  reference is a design decision that belongs in the PR text.
- **Public ids are opaque.** Prefix-check (`ten_`, `que_`, `qak_`, `evt_`, …) and
  never split on `_` — the nanoid body can itself contain `_` and `-`.
- **Enums are integers on the wire, permanently**, and the SDK parses them
  leniently per field. This is not a transitional state; see
  `.internal/agent/locked-decisions.md` for why a global string converter was
  rejected.
- **The spool never drops an event.** A payload Edge cannot decrypt is quarantined
  (`PayloadUnreadable`) — never sent, never deleted — and its lane keeps draining.
  Settling deletes the spool row, payload and all, and keeps a payload-free
  correlation in `settled` until `SettledRetention` removes it. Blanking the
  payload in place does not free a small payload's space; deleting the row does.
- **`netstandard2.0` is a contract with .NET Framework consumers.** No net8-only
  API in the core or Waas libraries without a `#if`.
- **The public API is written down** (1.0.0, 2026-12-02). Each library package's
  `PublicAPI.Shipped.txt` lists it, and the build fails on a difference (RS0016/RS0017):
  new API goes to `PublicAPI.Unshipped.txt`, and removing a Shipped line is a major version.

## Release

Tag-driven: pushing a `v*` tag packs every packable project to NuGet and attaches
self-contained `queuey` CLI binaries to a GitHub Release (`release.yml`). The tag
must be the committed version (2026-10-05): the deployment schema's `$id` names the
release tag of `<Version>` in `Directory.Build.props`, and the release's test step
builds with the tag's version, so a tag that is not the committed version fails
before anything is packed. A release is: set `<Version>`, regenerate the schema
(`QUEUEY_UPDATE_SCHEMA=1 dotnet test --filter DeploymentSchemaTests`), merge, then
tag the merged commit `v<Version>`.

Before the tag, `scripts/check-queuey-vectors.sh <path to ../Queuey>` must pass. It compares
the test vectors the CLI mirrors from Queuey — the egress guard's blocked and allowed addresses,
and the credential name rules — against Queuey's `origin/main`, so a range or rule added on one
side and not the other stops the tag. CI cannot run it: the Queuey repository is private.

## Across repos

| What | Where |
| --- | --- |
| Backend contracts the SDK mirrors | `../Queuey` (`src/Queuey.Api`, `Queuey.Ingress`) |
| Product-wide skills (hygiene, lenses, release) | `../Queuey/.claude/skills/`, also global |
| Edge operations runbook | `docs/edge-operations.md`, `src/Queuey.Edge/README.md` |
