# Security policy

This policy covers everything Queuey ships:

- the self-hosted images `queuey/server` and `queuey/console` (Docker Hub and `ghcr.io/queuey-ai`)
- the `queuey` CLI and the NuGet packages built from this repository
- the hosted service at queuey.ai

The self-hosted server is built from a private repository. This repository is where you report a
vulnerability in it.

## Reporting a vulnerability

Report it privately, not in a public issue:

**[Report a vulnerability](https://github.com/Queuey-AI/queuey-client/security/advisories/new)**

The form opens a private advisory that only you and the Queuey maintainers can read. You need a GitHub
account.

Please include:

- what is affected and its version: the image tag, or the output of `queuey --version`
- what an attacker can do, and what they need to do it
- the steps to reproduce it, or a proof of concept

Leave out real secrets, license files and payload data. Replace them with made-up values.

## What happens next

- We aim to acknowledge a report within three business days.
- We tell you whether we can reproduce it and what we plan to do.
- A fix ships as a new version of the image or package. The advisory is published when the fix is
  available, and it credits you unless you ask us not to.

Please give us the chance to ship a fix before you publish the details.

## Supported versions

Fixes go into the latest `1.x` release of the images, the CLI and the packages. Preview versions
(`0.1.0-preview.*`) get no fixes: upgrade to `1.x`.

## Everything else

A bug that is not a vulnerability goes in a
[public issue](https://github.com/Queuey-AI/queuey-client/issues/new/choose).
