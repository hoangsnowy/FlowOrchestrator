# Support and Release Policy

This page says which FlowOrchestrator versions get fixes, what each kind of version number promises, and
how to check a package that you have downloaded.

## Supported versions

| Line | Runtimes | Status | Gets |
|---|---|---|---|
| **2.x** | .NET 10 (LTS), .NET 11 (STS) | Current | Features, bug fixes, security fixes |
| **1.34.x** | .NET 8, .NET 9, .NET 10 | Maintenance until 28 May 2027, six months after 2.0.0 (28 November 2026) | Security and critical fixes only |
| 1.33 and older | — | Unsupported | Nothing. Upgrade to 1.34.x or 2.x |

The release dates are on the [GitHub releases page](https://github.com/hoangsnowy/FlowOrchestrator/releases).
1.34.x exists for hosts that cannot move off .NET 8 / .NET 9 yet. .NET 8 and .NET 9 reached end of support on
2026-11-10, so plan the move to .NET 10 and then to 2.x ([Migrating to 2.0](migrating-to-2.0.md)).

## Target frameworks

- Each major version supports the .NET versions that Microsoft supports on the day that major ships.
- A target framework is dropped **only in a major version**, timed to Microsoft's end of support for it.
  2.x targets `net10.0` and `net11.0`; both reach end of support in November 2028.
- A new .NET release is added in a minor version once it has a GA SDK, if every dependency ships for it.

## What a version number promises

FlowOrchestrator follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

| Change | Patch `2.0.x` | Minor `2.x.0` | Major `x.0.0` |
|---|---|---|---|
| Bug and security fixes | ✓ | ✓ | ✓ |
| New API, new options, new storage columns or tables added by the migrator | — | ✓ | ✓ |
| Removed or changed public API | — | — | ✓ |
| Changed behaviour or default that hosts can observe | — | in two cases, see below | ✓ |
| Dropped target framework | — | — | ✓ |

- **Public API** means every `public` and `protected` member of the `FlowOrchestrator.*` packages.
  Implementation types (stores, dispatchers, hosted services, the engine) are `internal` and may change in
  any release; reach them through `AddFlowOrchestrator(...)` and the interfaces it registers.
- **Changed behaviour in a minor.** A minor can change behaviour when the old behaviour lost work or was unsafe, or change a default that an
  option sets back. The changelog marks it with *Read this before you upgrade*. Security fixes come in the latest minor, together with these
  changes.
- From 2.0.1 on, every package is validated at pack time against the API of the last release, so a patch or a
  minor cannot remove or change a public member by accident.
- **Storage schema** changes are additive within a major and are applied by the built-in migrators at
  startup. A major may need a manual step; its migration guide says so. There has been one exception to the
  table above: the patch 2.0.1 added the table `FlowLoopProgress`. If your hosts run without the right to create tables,
  [Owning DDL changes](production-checklist.md#owning-ddl-changes) lists what each release adds.
- **Persisted work** (queued Hangfire jobs, Service Bus messages, stored runs) written by any version of
  the same major runs on every later version of that major. Crossing a major is covered by its
  migration guide, rehearsed before the release against a running app with live state.

### Going back to an earlier 2.x

The releases are built so that this is a redeploy, but **a rollback from one 2.x release to another is not part of our tests**. Try it on a test system first. (The way back from 2.0
to 1.34 is [rehearsed](migrating-to-2.0.md#rollback).)

- **Database:** keep it as it is. Later releases have only added tables and columns, and an earlier release does not use them.
- **Queued jobs and messages:** their format has only got additions since 2.0.0, and an earlier release ignores what it does not know.
- **Pinned runs:** 2.1 and older do not know pins and take the steps from their own manifest. [Turn pinning off](manifest-pinning.md#turning-it-on-two-deploys) first, and wait until no pinned run is in
  flight.
- **Your flows:** when the rollback also brings back an older version of a flow, [restart one host of it](versioning.md#during-a-rolling-deploy).
- **Bugs** that the later release has fixed are back.

## Deprecation

An API is marked `[Obsolete]` with a diagnostic id for **at least one minor version** before it is removed
in the next major. The message names the replacement.

## Verifying a package

Every package on nuget.org is built and pushed by
[`publish.yml`](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/.github/workflows/publish.yml)
through NuGet Trusted Publishing, with no long-lived API key.

- **A package from nuget.org:** nuget.org signs each package that it takes in. This checks that the file is as nuget.org has published it:

  ```bash
  dotnet nuget verify --all FlowOrchestrator.Core.2.3.1.nupkg
  ```

- **Build provenance.** The workflow signs an attestation for each `.nupkg` that it builds, with the workflow run and the commit. It is for the file as it was built. nuget.org adds its signature to the
  file, so a package from nuget.org is no longer that file, and `gh attestation verify` answers `HTTP 404` for it. For the file itself, download the artifact `nupkgs` of the
  [workflow run](https://github.com/hoangsnowy/FlowOrchestrator/actions/workflows/publish.yml), which GitHub keeps for 30 days:

  ```bash
  gh attestation verify FlowOrchestrator.Core.2.3.1.nupkg -R hoangsnowy/FlowOrchestrator
  ```

- **SBOM.** Each package contains an SPDX 2.2 software bill of materials at
  `_manifest/spdx_2.2/manifest.spdx.json`.
- **Symbols and source.** Symbol packages are on the nuget.org symbol server, and SourceLink points
  the debugger at the exact commit on GitHub, so you can step into FlowOrchestrator code without a
  local clone.

## Who maintains it

The owner of the GitHub repository, [hoangsnowy](https://github.com/hoangsnowy), maintains the library. Apart from the updates of Dependabot, all commits in its history are theirs. It is published under the
[MIT licence](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/LICENSE), without a warranty. There are target times for the answer to a security report, in the
[security policy](https://github.com/hoangsnowy/FlowOrchestrator/blob/main/SECURITY.md), and none for other issues.

## Reporting a vulnerability

Do not open a public issue. Use GitHub's
[private vulnerability reporting](https://github.com/hoangsnowy/FlowOrchestrator/security/advisories/new).
Fixes are released on every supported line the vulnerability affects.
