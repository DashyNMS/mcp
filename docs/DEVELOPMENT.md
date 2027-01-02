# Developer guide

## Layout

| Path | What it is |
| --- | --- |
| `src/DashyNMS.Agent` | The MCP tool layer: tools, redaction, result caps, device lookup. It stays in this repo with the host, so MCP runs standalone. Apps reference `DashyNMS.Agent.Shared` instead. |
| `src/DashyNMS.Agent.Shared` | Typed, read-only operations over a host-owned Core client, published as the `DashyNMS.Agent.Shared` package for in-process hosts such as DashyNMS mobile. No `ModelContextProtocol` reference. See [Shared package for mobile](#shared-package-for-mobile). |
| `src/DashyNMS.Mcp` | The host: settings, the startup check, tool policy, audit, and MCP over stdio or HTTP |
| `tests/DashyNMS.Agent.Shared.Tests` | The shared package's operations and its host contract |
| `tests/DashyNMS.Agent.Tests` | Tools against recorded LibreNMS JSON through Core's real APIs, plus redaction and caps |
| `tests/DashyNMS.Mcp.Tests` | Settings, the startup check, and end-to-end tests over stdio and HTTP against a stand-in LibreNMS |

## Core

The LibreNMS client, models and alerting logic come from [DashyNMS/core](https://github.com/DashyNMS/core) as the `DashyNMS.Core` package on GitHub Packages. Between releases, `Directory.Build.props` pins the server to a nightly or edge build via `DashyNMSCoreVersion`. The Shared package declares its minimum separately in `DashyNMSSharedCoreVersion`. Fixes to Core go to the Core repository.

GitHub Packages needs a login even for a public package: set `DASHYNMS_PACKAGES_TOKEN` to a token with `read:packages`. Locally, `gh auth token` works once `gh auth refresh -s read:packages` has added the scope; in Actions, `secrets.GITHUB_TOKEN` with `packages: read` (the package grants this repository read access).

To build against a local checkout of DashyNMS/core instead - a Core change and a server change together - set `DASHYNMS_LOCAL_CORE` to that checkout's folder.

## Build and test

You need the .NET 11 SDK and `DASHYNMS_PACKAGES_TOKEN` (see Core above).

```bash
git clone https://github.com/DashyNMS/mcp.git
cd mcp
dotnet build DashyNMS.Mcp.slnx
dotnet test DashyNMS.Mcp.slnx
```

Warnings are errors in this repo's own projects.

To run the server outside Docker, publish it once and point your client at the published program:

```bash
dotnet publish src/DashyNMS.Mcp -c Release -o publish
```

Don't use `dotnet run` in a client's configuration. It can write build output to stdout, which carries the MCP protocol.

## Transports and the tool call pipeline

`ServerSetup` registers everything that doesn't depend on the transport. `Program` adds stdio, or hands over to `Http/HttpServer` for `MCP_TRANSPORT=http`. Keep it that way round: a tool, cap or filter registered in one transport's branch would be missing from the other's.

Every tool call goes through, in this order:

1. **`ToolCallAudit`**, outermost, so it records exactly one entry however the call ends, including calls no tool runs for. A message filter outside the request filter catches calls the SDK can't read. What the SDK or the HTTP transport refuses before dispatch, such as an unsupported protocol version, isn't a call and has no entry. A call that asks for approval is recorded as `awaiting_approval`, and the answer to it is a call of its own. Its sinks must not throw or block: stderr and GELF each have a bounded queue.
2. **Structured content**: the result's JSON is sent as `structuredContent` too, inside the audit and outside everything that can answer for a tool.
3. **The rate limit**, when `MCP_RATE_LIMIT_PER_MINUTE` is set, counted per `ToolCallFilters.ClientOf`: the token's label, or `stdio`. The answer to a question this server asked isn't counted again.
4. **`LastKnownGoodFilter`**, unless `MCP_LAST_KNOWN_GOOD` is off: it keeps a complete answer, and gives it back, marked stale, when LibreNMS can't be reached. `ToolRunner` tells it how the call went through `ToolCallReport`. An operation that gives a partial answer must record that: `Sources.TryAsync` and `HostBoundary` do so through `SourceOutcomes`, and anything else that leaves part of an answer out calls it itself.
5. **The tool**, if `ToolPolicy` registered it. A tool that's off is never registered, so there's no check at invocation to forget.
6. **`ToolRunner`**, which redacts and caps the result, and adds `throttling` when the call's requests queued for a second or more.

Requests to LibreNMS, Unimus and Graylog each pass a `RequestLimiter`, which Core enters before each HTTP attempt's timeout starts (`IRequestGate`, DashyNMS/core#99).

Log through `AddDashyNmsLogging`. It writes each entry as one escaped, redacted line: the SDK logs client and tool names as they were sent, and stderr also carries the audit trail.

### Prompts and resources

`InvestigationPrompts` holds the prompts. A step names its tool, so one that's off is left out, and a prompt whose main tool is off isn't offered; `PromptTests` fails if a step names a tool that doesn't exist. What a person types goes into the text as a JSON string, one line and 200 characters at most. Review the wording like a tool's description.

`ResourceFolder` serves `MCP_RESOURCES_DIR`. A request's URI is only ever compared with the ones listed, so it can't become a path, and links are skipped whole. Reading one is logged with the client's label; prompts and resources aren't tool calls, so they leave no audit entry.

### HTTP

- `BearerGate` comes before every endpoint and lets only `/health` and `/ready` through without a token. A new endpoint needs one without doing anything.
- The host is built empty and Kestrel's endpoint set in code, so `appsettings.json`, the command line and `ASPNETCORE_` variables change nothing.
- Clients on protocol revisions before 2026-07-28 get a session, because they name themselves only once, at `initialize`. The SDK ties each session to the token's label and answers `403` to any other. Newer clients are served statelessly.
- The readiness check is Core's connection test, outside the request cap, single-flight and kept for 15 seconds.

### Handoff from DashyNMS

DashyNMS Desktop adds the bundled server to other agents with one setting, `DASHYNMS_HANDOFF`: a named pipe's name on Windows (up to 200 ASCII letters, digits, `-`, `.` and `_`), a Unix socket's full path elsewhere (up to 103 bytes on macOS, 107 on Linux). The server exits on anything else. It isn't a secret. When it's set, `Program` hands over to `Handoff/HandoffServer`, which takes every other setting from the app and none from the environment.

- **Protocol:** UTF-8 JSON, one object a line. The server sends `{"protocol":1}`. The app answers `{"protocol":1,"settings":{…}}`, with the environment variables' names as keys and text values, or `{"protocol":1,"refused":"signed-out"}` (also `off` and `settings`). The connection stays open. The app sends another line when anything changes, and closing it withdraws the settings.
- **Who's at the other end:** both ends open the pipe with `PipeOptions.CurrentUserOnly`, which checks the owner before anything is read. It doesn't tell one program of the same user from another.
- **Sessions outlive servers:** each change gets a new in-memory server. `HandoffSession` repeats the handshake for it and asks it whatever is unanswered. That's safe only for tools that read, as an unanswered call could be a change already made. So `HandoffServer` ignores `MCP_ENABLE_WRITES` and `LIBRENMS_WRITE_TOKEN`, whatever the app sends.
- **Failing closed:** with no settings, every tool is listed and answers with the reason, except `dashynms_help`. Reasons are fixed text and never quote the app.

### Building without HTTP

`-p:McpHttpTransport=false` leaves out `Http/`, `ModelContextProtocol.AspNetCore` and ASP.NET Core's shared framework. DashyNMS desktop bundles the server that way: it only uses stdio, the installers stay smaller, and what it ships can't open a port. CI's `stdio-only` job publishes it as desktop does. `MCP_TRANSPORT=http` stops such a build at startup.

### Changes a person approves

`acknowledge_alert` is the only tool that writes. It's registered only with `MCP_ENABLE_WRITES=ack`, and no path reaches a write without a person's yes to a question this server asked:

1. `AlertAcknowledger.ProposeAsync` reads the alert with the ordinary token and works out what LibreNMS would acknowledge, from Core's `AlertActions`.
2. `AcknowledgeTools` keeps that in `PendingApprovals` and throws `InputRequiredException` with the question and a random reference. A client on the 2026-07-28 protocol sends the call again with the answer. For an older one the SDK sends `elicitation/create` and runs the call again itself, so there's one path for every client and transport.
3. The answer must carry the reference, come from the same token label and have the same arguments. The reference works once, for at most ten minutes: with 200 waiting for one token label, its next question drops its oldest. Only an accepted form with `approve` true counts: the box is there because a client may accept an empty form without showing it. The client's own word is all there is, so one that answers for its user can't be told apart from a person.
4. `ApprovedAlertsApi` lets Core write only to the faults that were approved. It uses `AcknowledgeClient`, the one holder of the write token, which shares the request limit. The faults are read again just before the write, and nothing is sent if one has joined. LibreNMS has no conditional write, so one that joins between that read and the write, or before Core's single repeat after a dropped connection, can still be covered. After the approval nothing is cancelled, and the result is what was read back.

A client that can't ask gets the proposal and nothing happens. Never add an argument that confirms: a model could set it. The pending approvals are in memory, so with several copies of the server behind one address an answer that reaches another copy is refused, and the tool has to be called afresh to ask again.

Another write tool needs its own value of `MCP_ENABLE_WRITES`, its own question and the same tests as `AcknowledgeTests`.

### Audit entries

`AuditRedactor` decides what is recorded of a call's arguments. When a tool gains a parameter nothing needs changing: only declared parameters are recorded, strings go through the redactor and lose the server's own credentials (`McpOptions.Secrets`, where a new credential setting must be added), and long text is recorded by its length. A result never reaches the audit at all. GELF delivery is a bounded background queue; entries are kept small enough for one UDP packet, and `GelfAuditTests` holds them to it.

## Container image

```bash
docker build -t dashynms-mcp .
```

The Dockerfile cross-compiles for the target architecture, so `docker buildx build --platform linux/arm64 .` is as fast as a native build. Base images are pinned by digest and kept current by Dependabot.

`image.yml` smoke-tests every build: with no settings, the image must exit with code 2 and name what's missing; over HTTP against a stand-in LibreNMS, it must answer its probes, refuse a request without a token and answer one with. Pull requests stop there. The builds below publish it to `ghcr.io/dashynms/mcp`.

## Builds and releases

Every DashyNMS repository builds the same way, and numbers its releases by year: `27.1.0` is the first of 2027, `27.2.0` the second, and `27.1.1` a fix to the first. Any release except a fix may have a breaking change.

| Workflow | When | Version | Publishes |
| --- | --- | --- | --- |
| **CI** (`ci.yml`) | every pull request, and first in each build below | none | nothing |
| **Edge build** (`edge-build.yml`) | every commit to `main` | `27.1.0-edge.<build>` | image `edge`, `sha-<commit>`; Shared; binaries on a prerelease |
| **Nightly build** (`nightly-build.yml`) | 00:00 UTC (GitHub may start it late) if `main` changed since the last nightly, or by hand | `27.1.0-nightly.<build>` | image `nightly`; Shared; binaries on a prerelease |
| **Release build** (`release-build.yml`) | a tag `v27.1.0` is pushed | `27.1.0` | image `latest`, `27.1`; Shared; binaries on the release |
| **CodeQL** and **Dependency submission** | as their names say | none | nothing |
| **Wiki** (`wiki.yml`) | the guide changes on `main` | none | the [repository wiki](https://github.com/DashyNMS/mcp/wiki) |

Each also publishes the image under its exact version. The builds share `binaries.yml`, `image.yml`, `image-publish.yml` and `shared-package.yml` with `shared-checks.yml`. Nothing is published until CI, every binary and the image build have passed. The image goes last, because it moves the tags people follow; `edge` only moves for `main`'s newest commit. `<build>` is the workflow's run number, so don't rename a build's file without raising `<Version>` at the same time. If an edge or nightly build fails part way, run it again by hand. Release retries preserve existing assets and upload only missing files. Existing files and the checksum manifest must match the retry's bytes; otherwise finish from the original build artifacts.

**Releasing:** check that `docs/releases/<version>.md` reads well, then tag `main`'s newest commit and push only the tag:

```bash
git tag v27.1.0 origin/main && git push origin v27.1.0
```

The tag has to match `<Version>` in `Directory.Build.props`. Don't create the release on GitHub first, because everyone watching would be told about an empty one: the build creates it at the end, with its [notes](#release-notes). A release needs Core pinned to a release too, or the build stops before publishing anything. Then raise `<Version>`, so later edge and nightly builds rank above the release.

If it fails there's no release:

- **Nothing on `main` has to change:** run **Release build** by hand with the tag. The Shared package, if it was already pushed from that commit, is kept after its provenance is checked.
- **It needs a fix:** the tag has to be on `main`'s newest commit, so merge the fix, then move the tag: `git push --delete origin v27.1.0`, `git fetch origin`, `git tag -f v27.1.0 origin/main` and `git push origin v27.1.0`. If the Shared package was already pushed, that version is used up: raise `<Version>` first.

### Release notes

Every DashyNMS repository writes its release notes the same way. **`docs/releases/<version>.md` is the one set of notes for the version in `Directory.Build.props`.** It covers everything since the last release and grows as changes merge. Nothing else is written by hand: not a GitHub release's text, and not a file for each nightly.

**In the pull request that makes the change:**

- If a user of this repository would notice it, add or update its line in that file. A `feat`, `fix` or `perf` nearly always needs one. `ci`, `test`, `docs`, `chore`, `refactor` and dependency updates don't, unless someone would notice.
- Put it under `## Breaking`, `## New`, `## Changed` or `## Fixed`, in that order, as a list item: `- **What it's about:** what's different now, in plain words.` Other headings fail CI.
- Write for the person using or running the server: what they can do now, in one to three short sentences. Name the tools and settings they need. Leave out issue and PR numbers, class names and how it was built.
- Group related changes into one line. Several PRs that improve the same area share a line, so add to the existing one before starting another.
- Say what's true of the release as a whole. If a later change alters or undoes something that hasn't been released, edit its line rather than adding another. A fix to something that has never been released has no line.
- Breaking changes say what the reader has to do.
- Never edit a released version's file. Never put download tables, filenames or build numbers in it: they differ for each build.

**What the builds do with it:**

| Build | Notes |
| --- | --- |
| CI | fails if the file is missing, empty or has other headings |
| Edge | a tag and prerelease with links to the file and to the changes since the last edge build |
| Nightly | a tag and prerelease with a copy of the file, and a link to the changes since the last build |
| Release | the last step creates the release with the file as its notes |

**Raising `<Version>`:** the same pull request adds `docs/releases/<new version>.md` with its first line, because CI won't pass without it.

## Standalone binaries

`binaries.yml` builds one self-contained, single-file executable each for `win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64` and `linux-arm64`, with the HTTP transport. They're separate from the builds DashyNMS desktop bundles, and checked separately. Every build runs on its own platform and goes through:

1. `scripts/publish-binary.py build`: publish, fail unless the result is exactly one file, and collect the licences of what's inside it.
2. In the edge, nightly and release builds, `scripts/macos/sign.sh` for macOS: a Developer ID signature with the hardened runtime, notarised by Apple, as desktop's are. It needs the six `MACOS_*` and `APPLE_*` secrets desktop uses in a `DashyNMS_MacOS` environment in this repository, limited to `main`, and the build stops without them rather than publish something macOS would block. Windows builds are unsigned until there's a signing identity (DashyNMS/desktop#109).
3. `scripts/publish-binary.py pack`: one archive and its SHA-256.
4. `scripts/smoke-binary.py`: unpack that archive and run it, refusing to start without settings, then over stdio and HTTP against a stand-in LibreNMS.

Then every archive is checked together and `SHA256SUMS` made. Pull requests stop there, with the result kept as the `standalone-binaries` artefact. The builds that publish attest the archives' provenance first. Published files don't change. A release's build that's run again only adds the ones that are missing.

## User guide and wiki

Use inline Markdown links and fenced code blocks in `docs/guide`. The shared
wiki converter does not support reference-style links or indented code blocks.

The user guide is in [`docs/guide`](guide/README.md): getting started, installation, how-to pages and reference. It's for people who run the server or use it through an app, so keep developer material here instead. Keep installation pages in `installation/`, user tasks in `how-to/` and reference pages in `reference/`. Use relative Markdown links, images with alt text and simple Markdown.

**Any change to what the server does must also be made in the user guide, in the same PR.** That covers a new tool or setting, a changed default, a limit, what's sent or kept, and anything in `reference/tools.md` or `reference/settings.md`. The README is the short version; keep the two saying the same thing.

`docs/guide` is the source and the wiki is only where people read it, matching DashyNMS/desktop (#163). The **Wiki** workflow copies the guide to the [repository wiki](https://github.com/DashyNMS/mcp/wiki) whenever it changes on `main`. `scripts/Publish-WikiGuide.py`, the same script as Desktop's, names each page after its first heading, turns `README.md` into Home, rewrites links, and builds the sidebar from the order of `README.md`'s links, grouped under its level-two headings. Wiki pages are flat, so each page needs a unique title, and every page must be linked from `README.md`. Pull requests that touch the guide run the same conversion as a link check. Edits made in the wiki itself are replaced the next time it's published.

Use synthetic data, `example.net` and documentation address ranges only. To preview the pages:

```bash
python3 scripts/Publish-WikiGuide.py docs/guide /tmp/wiki --repository DashyNMS/mcp
```

### The guides the help tool reads

`dashynms_help` (#164) answers from guides embedded in `DashyNMS.Agent.Shared`: this repository's `docs/guide`, and copies of Desktop's and Mobile's under `src/DashyNMS.Agent.Shared/Help/Guides`. `guides.json` records the version and commit of each copy, and every result says the product and release it describes. Copy a guide with:

```bash
python3 scripts/update-guides.py desktop <commit>
```

Do it for both when a release is prepared, with the commits being released, after taking out wording such as "until 2.0 is released" here and there, and whenever a feature people will ask about changes. `HelpLookup` in Shared does the work, so other hosts run it in process: it needs no client, and `HelpLibrary` requests nothing unless its host turns refreshing on (`MCP_HELP_REFRESH` here). Say so in an app's privacy notice before turning it on there. Guide text goes through the redactor and counts as data, like anything else a tool returns.

`MCP_TOOLS_ALLOW=dashynms_help` is the one configuration that starts without LibreNMS.

## Rules for tools

- Every tool is read-only, and its MCP annotations say so, except `acknowledge_alert`. A test fails if another isn't. See [Changes a person approves](#changes-a-person-approves).
- Every string a tool returns goes through the redactor. Add a failing test to `RedactorTests` before fixing a gap.
- A tool's `data` is a record listed in `ToolOutputs`, which its output schema is generated from (`ToolOutputSchema`). Every tool test holds its result to that schema through `OutputContract`, undeclared properties included. A client may refuse a whole result over one property, so a schema requires only what can't be missing and sets no formats.
- Summaries and error messages are our own sentences. Device text goes only under `data` or `details`.
- Tool and parameter descriptions are prompts: review them like code.
- Logs go to stderr only, and never include a token or password.

## Commits, pull requests and issues

Dependabot uses `build(deps): ...` for every ecosystem. Authenticated Dependabot may use generated capitalisation and exceed 72 characters.

Every change goes through a branch and a pull request into `main`, one issue per PR, and is squash-merged, so the PR title becomes the commit on `main`. PR titles, commit messages and issue titles follow [Conventional Commits](https://www.conventionalcommits.org/) in plain words, the same standard as every DashyNMS repository:

```
type(scope): what changes, as the user would notice it
```

- **type:** `feat` (new), `fix` (was wrong, now works), `perf`, `refactor` (no behaviour change), `docs`, `test`, `build` (projects, packages, versions), `ci`, `chore`, `revert`.
- **scope:** the area, in lower case: `tools`, `alerts`, `devices`, `events`, `health`, `ports`, `graphs`, `logs`, `graylog`, `unimus`, `config`, `redaction`, `settings`, `transport`, `image`, `core`, `deps`. Separate two with a comma, or leave it out when there's no single area. A new area can add a scope; add it here in the same PR.
- **description:** says what changes, not how. Lower-case start, no full stop, the whole title under about 72 characters.
- **Issue numbers:** never in the title. `Closes #NN` goes in the PR description, which then says briefly what changed and how it was checked.
- **Breaking changes:** a `!` after the scope, and a sentence saying what breaks.
- **Issue titles:** the same form, worded as the result the fixing PR will deliver, so the PR can reuse the title. An epic ends with `(epic)`. Labels carry the rest.
- **Release notes:** a change users would notice adds its line to `docs/releases/<version>.md` in the same PR. See [Release notes](#release-notes).
- **Attribution:** commits, PRs and release notes carry no AI attribution or `Co-Authored-By` lines.

Examples:

```
fix(alerts): recoveries match by fault_id
feat(tools): list device groups and locations
build(image): smaller container image
docs: setting up Claude Desktop
```

## Typed device search for host-owned clients

`src/DashyNMS.Agent.Shared` contains typed host operations (device search first) and their dependency closure:
request/result records, directory/scope caches, device summaries, paging, redaction,
options and argument exceptions. It references Core, with no MCP or Agent adapter
reference. Existing namespaces remain unchanged; Agent forwards moved public types.
Options remain together to preserve existing signatures. The later Batch 5
operations below extend the same boundary to every network tool. MCP discovery, JSON shaping,
byte caps and ToolRunner remain in Agent. The solution and Docker restore include
the Shared package. No Core pin or mobile code changes are part of this step for mobile #596.

MCP continues calling `DeviceSearch.FindDevicesAsync`, using its shared directory,
scope, options and redactor. It retains brief/verbose output, MAC observations,
ranking, filters, paging, cancellation and ToolRunner error handling. This lower-level
API propagates sensitive exceptions and is intended for adapters with a reviewed
error policy. It is not the safe host boundary.

Other hosts should reference **the Shared package only** and use:

```csharp
using var search = HostDeviceSearch.Create(capturedClient, hostClock,
    serverTimestampsAreUtc: capturedTimestampSetting);
var outcome = await search.FindDevicesAsync(new FindDevicesRequest(Query: query), token);
// outcome.Result is a redacted success (possibly empty); otherwise outcome.Error
// contains a fixed DeviceSearchFailure code and fixed message.
```

The factory rejects missing client/clock and creates new caches without registering
services, reading environment variables or constructing transports. Supply a client
bound to one immutable connection generation, using host credentials, trust and
failover. Dispose the executor on switch/sign-out/settings changes. Disposal cancels
in-flight waits and refuses future calls, including warm-cache calls. It does not
dispose the client. Hosts must still discard results/evidence if their generation
has changed after a call returns; cancellation cannot make that transition atomic.
Never pass a mutable session client whose requests can switch to another connection.

`HostDeviceSearch` does not log or return exception objects, server messages, bodies,
URLs or ambiguity candidates. Invalid/ambiguous requests, refusal, not found, timeout,
unavailable source and unexpected failures have fixed codes/messages. Cancellation
of the caller or generation propagates as OperationCanceledException. An unrelated
transport cancellation maps to Timeout. A host-supplied deadline token also cancels;
the host distinguishes deadline expiry from user cancellation using its own token
sources. Hosts may log only reviewed metadata (tool, code, duration, generation).
No partial success is returned: required-source failure makes the whole search fail.

Caller cancellation reaches APIs and semaphore waits. Late cancelled responses are
not cached or returned. The host boundary also bounds its wait with WaitAsync;
late executor faults are observed and discarded without logging. An uncooperative
request can continue holding a cache semaphore until it finishes. Bound each call
with a deadline; if a cancelled transport does not finish, retire that generation
and create a new connection-bound instance before retrying.
Retiring the generation prevents new work through this boundary, but cannot stop
an already-issued request on a transport that ignores cancellation.

Results redact recognised secret patterns before either formatter sees them.
They remain untrusted network data: hosts must apply marker/control sanitisation,
presentation budgets and evidence ownership checks. Redaction does not anonymise
names, addresses or topology; raw matching/counts can disclose existence. Do not
use search as an authorisation boundary. Typed rows have a 50-match cap but no
string/byte cap. MCP adds its existing JSON cap. ARP observations can be numerous.
Device/group lists cache for 60 seconds, while membership/ARP use separate calls;
results have no freshness metadata and are not an atomic snapshot.

### Open alerts for host-owned clients

`OpenAlerts` (namespace `DashyNMS.Agent.Alerts`) is the alerts open now as typed groups, one
per rule firing on a device, from Core's `AlertGrouping`. `active_alerts` builds its open view
on it, so MCP and other hosts share grouping, worst-first order, filters, paging and totals; MCP
keeps its JSON shape, brief/verbose fault lists and byte cap. Each `OpenAlertGroup` carries:

- its device and rule key (`AlertGroupKey`), a type of its own so it is never taken for a
  fault or alert id;
- a source-qualified representative (`AlertKey`: `fault:12` or `alert:12`), the first
  unacknowledged fault, so a fault and a legacy alert with the same number stay distinct;
- severity, an active, acknowledged or partly acknowledged state, fault and acknowledged
  counts, up to 25 faults with their own keys and a count of the rest;
- the hostname and redacted `DeviceSummary`.

Recovered rows are dropped even if the server returns them, as `OpenAlertTotals` already
did, so a recovered fault never keeps its group open. Hosts resolve a device to its id
themselves. `HostOpenAlerts` is the safe boundary, shared with `HostDeviceSearch` through
`HostBoundary`: fixed `HostFailure` categories and messages, no server text, cancellation
that wins over late results, and no partial success. If the device list or alerts can't be
read, the call fails rather than reporting no alerts. `Fixtures/OpenAlerts` holds the shared
synthetic fixture, and `SharedOpenAlertsHttpFixtureTests` serves it over loopback HTTP to
both adapters.

### Device summary for host-owned clients

`DeviceSummaries` (namespace `DashyNMS.Agent.Devices`) reads one device by id from
`devices/{id}` and shapes it: the redacted `DeviceSummary` with Core's `ReportedState`, uptime
(null when LibreNMS reports none or zero) and a `DeviceLocation` with the location's id, its
trimmed and redacted name and its exact LibreNMS name for host-side filters. `devices/{id}` can
send the location as the whole JSON record, which Core keeps as text; the name and, when the
device has no `location_id`, the id are read out of it. `device_health` builds its `device` and
`uptime_seconds` from the same read and shaping; its JSON is unchanged, and when the read fails it
still answers from the device list it resolved from.

`HostDeviceSummary` is the safe boundary, through `HostBoundary` like the others. It has no
fallback: a device the server doesn't return, or returns under another id, is `NotFound`, and any
other failure fails the call, so a list row is never reported as the device asked for. It holds no
cache. `Fixtures/DeviceSummary` holds the shared synthetic fixture, and
`SharedDeviceSummaryHttpFixtureTests` serves it over loopback HTTP to both adapters. Mobile's
Intelligence `device_summary` is a reviewed narrower profile of `device_health` built on it.

### Device resolution for host-owned clients

`DeviceResolver` (namespace `DashyNMS.Agent.Devices`) is in the shared package. It turns the
`device` a model gives (ID, hostname, display name, sysName or IP address) into one device, in the
same tiers for every tool: ID, then an exact name or address, then the short hostname, then part of
a name, stopping at the first tier that finds anything. Several matches in a tier is ambiguous,
never a guess. MCP's tools call `ResolveAsync`, whose `ToolException` sentences and candidate list
are unchanged. `FindAsync` returns the same tiers as a `DeviceResolution`: `Found` with the redacted
`DeviceSummary`, `Ambiguous` with up to five redacted `DeviceCandidate`s and the rest counted, or
`NoMatch`.

`HostDeviceResolver` is the safe boundary, through `HostBoundary` like the others. An empty phrase
is `InvalidRequest`, and a device list that can't be read fails the call with its category; it's
never reported as no match. Each instance caches the device list for a minute, so one per captured
connection, disposed on a switch. `Fixtures/DeviceResolution` holds the shared synthetic fixture,
and `SharedDeviceResolutionHttpFixtureTests` serves it over loopback HTTP to both.

### Tool catalogue for hosts

`ToolText` and `ToolCatalogue` (namespace `DashyNMS.Agent.Catalogue`) hold every tool's name,
title, description and parameters. `ToolText` is constants because attributes take nothing else;
each tool's `[McpServerTool]` and `[Description]` attributes read them, so there is one copy of each
description. `ToolCatalogue` gives hosts the same as records: each parameter's type (string,
integer, boolean or string list), whether it's required, its default, its documented values or
range, and its description, plus the other tools each description names (`NamedTools`).

A host that describes tools to a model without MCP reads the catalogue and never rewords it. It
may leave out a tool or parameter it doesn't support yet, and must leave out one whose `ReadOnly` is
false unless it asks a person before each use. Text written for one host, such as a
shorter description for a phone, doesn't go in the catalogue.

`Fixtures/tools-list.json` in `DashyNMS.Mcp.Tests` records each tool's raw `tools/list` JSON, and
the stdio smoke test holds the running server to it byte for byte. The tools are sorted by name
because the SDK lists them in no fixed order. The same test, and `ToolCatalogueTests` against the
recording, hold the listed names, descriptions and schemas equal to the catalogue. When a tool's
text changes on purpose, change `ToolText`, then replace the recording with the list the failing
test prints (gzipped, then base64) and review the diff.

### Verification and publication follow-up

No builds/tests were run locally for this step, as requested. CI must run the whole
solution. `DeviceSearchTests` retains synthetic transport parity and independent
MCP field expectations, ranking/paging, scope/MAC, redaction, cache isolation,
semaphore cancellation and late-response coverage. `HostDeviceSearchTests` in the
Shared-only test project covers safe server/transport failures, invalid versus
empty results, retirement of uncooperative requests, caller cancellation and the
absence of direct MCP/adapter assembly references. It also covers API timeout and
admin-only flags, transport argument failures, cancellation/completion races, late
fault observation, retirement and MAC empty/404 outcomes. The observer test awaits
its fault-only continuation; it does not force GC or assert process-wide unobserved
exception events. These are test additions, not passing
results. The existing CI solution commands pick up the new project.

The assembly-reference test inspects only `GetReferencedAssemblies()` on the Shared
assembly. It does not traverse Core or other dependencies, inspect resolved NuGet
assets/native libraries, detect dynamically loaded assemblies, or validate trimming
and AOT. It is a direct-reference guard, not a complete dependency graph audit.

Only the Shared package is published (see below). Agent's type forwards and MCP schema discovery
are not covered by that pipeline and need their own verification before any Agent
package is published. Audit and publish the shared synthetic fixture bundle
separately; this pipeline does not publish fixtures.

Static mobile dispatch/schema and generated serialisation, freshness metadata,
compact formatting/evidence, matched cross-adapter fixtures, mobile session races,
Release iOS trimming/AOT, simulator/device execution, Android Release runtime and
size/token/performance measurements remain unverified follow-ups. MCP-free source
references alone do not prove the transitive graph or mobile runtime compatibility.
The shared Batch 5 operations are documented below. Mobile adapters and device
acceptance remain separate consumer work; Diagnostics remains outside this migration.

### Shared package for mobile

`shared-package.yml` runs `shared-checks.yml` and then publishes. The checks build and
run solution tests, pack **the Shared package only**, inspect its metadata/licence/commit and
restore, build and execute a minimal package-only .NET 11 consumer in a fresh
NuGet package directory. The exact Shared ID maps to the local packed feed;
`DashyNMS.*` dependencies still map to GitHub Packages. The smoke check rejects
Agent/MCP packages and project dependencies, checks the resolved Core baseline,
and records the complete resolved library list and package SHA-256 in
`shared-provenance.json`. This is an inventory and direct boundary check, not
proof of mobile runtime compatibility or of the absence of dynamic loading.

Package identity is `DashyNMS.Agent.Shared`, with the same version as the build it
comes from, such as `2.0.0-edge.12`. `2.0.0-ci.<run ID>.<attempt>` packages came before
and rank below every edge package. `2.0.0-dev` is for local
packs only. The Shared package's Version and PackageVersion share the same value; the SDK derives
assembly and informational versions from it. CI builds with that value and repository
commit, tests without rebuilding, then packs without building or restoring. The smoke
check compares packed, producer and clean-consumer DLL bytes and checks assembly
metadata. The verify job then publishes the package's SHA-256 as a job output; later
jobs compare their downloads with that output, not with the report inside the artefact.

The Shared package is MIT licensed, copyright (c) 2026 Thomas Pickup, like the rest of the
repository. The package declares the `MIT` expression and bundles its own
`LICENSE` (identical to the repository's) and `NOTICES.md`; the check fails if
either drifts. Core and its dependencies are restored by the consumer under their
own terms, and the smoke consumer collects their licence evidence the same way
the image build does (see `docs/dependency-licences`).

#### Core compatibility

The standalone server uses `DashyNMSCoreVersion` in `Directory.Build.props`. Shared
builds and declares its minimum dependency using `DashyNMSSharedCoreVersion`. A
host that pins a newer Core can use it with the same Shared package. The
`core-compatibility` job checks the Shared minimum and the standalone server's
pin. For each entry it:

- builds the Shared package from source against that Core with warnings as errors (source
  compatibility, for a future producer pin), and
- restores the **downloaded package** into the Shared-only test project in a fresh
  package directory beside an exact pin of that Core, checks the resolved graph has
  one Core at that version and no Agent/MCP packages, compares the restored DLL with
  the verified package, and runs `DashyNMS.Agent.Shared.Tests` on that combination
  (`scripts/verify-shared-core-compatibility.py`). This is the binary a host runs.

Update the matching matrix entry when either pin changes. Add a consumer's
exact Core version if the existing entries do not cover it. A failing entry
blocks publication. Review changes to the standalone pin for their effects
on alert and tool behaviour.

The move from `2.0.0-ci.34` to `2.0.0-ci.64` (for the reported device state) was
reviewed that way: MCP calls none of the changed alert actions or graph legends, the
new transport members default or pass through, and Core's compatibility flags still
read an omitted value as false. The ranking tests in
`DeviceSearchTests` live in the Agent test project and run against MCP's pin only;
the Shared-only tests cover the host boundary, failures and cancellation. This is
plain .NET evidence, not mobile trimming/AOT, Android runtime or device behaviour.

The move from `2.0.0-ci.64` to `2.0.0-ci.74` (#156, for LibreNMS 26.11) was reviewed
the same way. `DeviceDetails` and `TraceEndpoint` now read FDB VLANs through
`FdbVlanResolver`, and `alert_rules` reports Core's 26.11 removed columns, flagging any
removal when the server version is unknown. The other changes in the range don't reach
MCP's output: Spotlight's typed references (MCP doesn't call `AskAsync`), settings
fields, the Network Search lookup and the new API members (all additive, none called
by a tool).

The move from `2.0.0-ci.74` to `2.0.0-ci.76` (#121, core#90 Batch 3) holds one Core
change, core#75: request measurements count LibreNMS 26.10 `faults` polls as alert
requests. MCP attaches no `RequestObserver`, so its output is unchanged; the move keeps
MCP, the Shared package and mobile on one Core. The licence is unchanged.

The move from `2.0.0-ci.76` to `2.0.0-ci.79` (core#90 Batch 4) holds two Core changes.
core#95 names ignored and unreported devices in Intelligence status cards, which MCP
doesn't build. core#98 shares the ChatGPT route's instructions and tool running with
Desktop's agent providers and adds provider, handoff and personality settings: all
additive, and none called by a tool (MCP doesn't call `AskAsync` or build instructions).
MCP's output is unchanged; the move keeps MCP, the Shared package, mobile and Desktop on
one Core. The licence is unchanged.

The move from `2.0.0-ci.79` to `2.0.0-ci.83` (core#90 Batch 5) holds one Core change,
core#99: an optional `RequestGate` on the three clients, null by default. MCP sets it to
cap requests in flight (#38); Shared's operations are unchanged, and so is the licence.

The move from `2.0.0-ci.83` to `2.0.0-ci.84` (core#90 Batch 6) holds one Core change,
core#101: event and alert log reads that continue back from a time, which the windowed
tools use on busy networks (#70). An `ILogsApi` that doesn't say it can, such as mobile's
connection-bound wrappers, is read as before. The licence is unchanged.

The move from `2.0.0-ci.84` to `2.0.0-edge.1` (core#90 Batch 7) holds core#104, the update
channels Desktop offers, and core#103, how the package is built and published. No tool
checks for updates or reads those settings, so MCP's output is unchanged. The licence is
unchanged.

The move to `2.0.0-nightly.1` uses Core's first nightly for 2.0.0.
MCP and the Shared package use the same pin, with updated licence evidence.

The move from `2.0.0-nightly.1` to `2.0.0-nightly.3` (core#90 Batch 8) holds core#118, the
guide loader the help tool is built on, and build script changes. Nothing MCP already called
has changed, so its other output is unchanged. The licence is unchanged.

Batch 10 moves the standalone server to `2.0.0-nightly.5` for Desktop. Core #121
adds instructions for Intelligence providers that cannot search the web. MCP tools
do not use those instructions. Shared's minimum remains `2.0.0-nightly.3`.
The Core licence is unchanged.

The move from `2.0.0-nightly.5` to `2.0.0-nightly.11` (Refs #185) updates
only the standalone pin. Shared's minimum remains `2.0.0-nightly.3`; the
compatibility matrix also names the exact `2.0.0-nightly.11` host pins for the
coordinated mobile move and Desktop #656. Each entry checks both Shared source
and the packed Shared binary, as above. Mobile must wait for these checks and
a new Shared package published from `main` before moving its pin.

Core #120 adds the shared demo network and an optional connection handler;
Core #123 renders demo graphs as PNG. MCP does not install a demo handler, so
its network transport and tool output remain unchanged. Core #111 selects
Microsoft.Extensions dependencies by target framework; its net10.0 dependencies
are on the existing 10.x line, requiring no MCP package changes. The remaining
changes are repository and build maintenance. No consumer API migration is
required. The package records source commit
`a8fa7b587c6c0fd597e4ccc1f39faf5138d60162`, matching the successful
[Core nightly publish run](https://github.com/DashyNMS/core/actions/runs/46118075793).
Licence evidence is regenerated from that package and commit: the MIT terms and
copyright are unchanged, with only a final newline added upstream.

The move to `2.0.0` (#193) pins both the standalone server (`DashyNMSCoreVersion`)
and Shared's minimum (`DashyNMSSharedCoreVersion`) to the published `DashyNMS.Core`
`2.0.0` release, and aligns all four `shared-checks.yml` Core compatibility entries
on `2.0.0`. The only commit in Core between `2.0.0-nightly.11` and `2.0.0` is
repository and build maintenance (`DashyNMS/core#131`), so MCP and Shared behaviour
are unchanged. The package records source commit
`db58bbcd3a115b08781d64237e73ab809c158d50`, matching the successful
[Core release publish run](https://github.com/DashyNMS/core/actions/runs/46236613283).
Licence evidence is regenerated from that package and commit; the MIT terms and
copyright are unchanged.

The move to `2.1.0-edge.24` (#222) pins both the standalone server and Shared's
minimum to the Core edge package with the shared log-window rules
(`DashyNMS/core#172`), and aligns all four `shared-checks.yml` entries on it.
Shared's `LogReads`, `DeviceTimeline.ReadBackAsync`, `AlertLogKinds` and
`LogSearch` now use Core's `LogWindowReader`, `AlertLogChanges` and
`GraylogWindowSearch`, and `what_changed` counts Graylog for past windows.
Core 2.1 targets .NET 10 and changes `IDashboardLayoutService`, which MCP does
not implement; MCP builds unchanged against it. A host on Core 2.0 must move to
2.1 before taking a Shared package built from this pin. The package records
source commit `f144812b4ea92bda5ce28995ad5e6af984296b87`, matching the successful
[Core edge build](https://github.com/DashyNMS/core/actions/runs/49555506553).
Its licence evidence was written by hand from the restored package and that
commit (#224); the MIT terms and copyright are unchanged. Core 2.1 also brings
`Microsoft.Extensions.*.Abstractions` 10.0.16, with evidence fetched as usual.

The move to `2.1.0-edge.35` (#220) pins both the standalone server and Shared's
minimum to the first Core package with everything `FirmwareVulnerabilities` reads:
advisory results with a `StatusReason` (`DashyNMS/core#183`) and a cache that can be
written on iOS (`DashyNMS/core#189`). All four `shared-checks.yml` entries are aligned
on it. The package records source commit `1f01a79fcab60361231107f232106a83483da5f9`.
Its licence evidence was written by hand from the restored package and that commit;
the MIT terms and copyright are unchanged, and so are Core's own dependencies.

The move to `2.1.0-edge.39` pins both the standalone server and Shared's minimum
to the Core package with vulnerability definitions for 167 operating systems
(`DashyNMS/core#197`), for Desktop's bundled server, which must read the
advisory cache with the Core version that wrote it. All four `shared-checks.yml`
entries are aligned on it. No tool or Shared operation changes. The package
records source commit `60156d55cecc21760ea1e43abcd552e8a9ad4226`. Its licence
evidence was written by hand from the restored package and that commit; the MIT
terms and copyright are unchanged, and so are Core's own dependencies.

The move from `2.1.0-edge.39` to `2.1.0-nightly.29` pins both the standalone server
and Shared's minimum to the nightly expected to become Core 2.1.0, and aligns all
four `shared-checks.yml` entries on it. It holds `DashyNMS/core#199` (local models
and attached context for Intelligence), `DashyNMS/core#202` (sensor readings after a
refusal, in `SensorMonitor`) and a documentation change. MCP uses none of the changed
types, so no tool or Shared operation changes. A nightly ranks above every edge
package of the same version, so a host pinned to a Core edge package must move to
this nightly before taking a Shared package built from this pin. The package records
source commit `0d14065c3c011d3cb7cf6e2f3fb766af699f284f`. Its licence evidence was
written by hand from the restored package and that commit; the MIT terms and
copyright are unchanged, and so are Core's own dependencies.

The move to `2.1.0` pins both the standalone server and Shared's minimum to the
published `DashyNMS.Core` `2.1.0` release, and aligns all four `shared-checks.yml`
entries on it. The release and `2.1.0-nightly.29` are built from the same commit,
`0d14065c3c011d3cb7cf6e2f3fb766af699f284f`, so MCP and Shared behaviour are
unchanged. The package matches the
[Core release build](https://github.com/DashyNMS/core/actions/runs/52015977114).
Its licence evidence was written by hand from the restored package and that commit;
the MIT terms and copyright are unchanged, and so are Core's own dependencies.

The move to `2.2.0-edge.43` (#252) pins both the standalone server and Shared's
minimum to the first Core package for .NET 11, and aligns all four
`shared-checks.yml` entries on it. Core 2.2 has no `net10.0` build, so this
repository moves to .NET 11 with it, and a host must do the same before taking a
Shared package built from this pin. Core's API is unchanged and its two
`Microsoft.Extensions` abstractions move to 11.0.1. The package records source
commit `1e4a82c1becc7bc5fa5da16f7c637ea729103fde`, matching the successful
[Core edge build](https://github.com/DashyNMS/core/actions/runs/52527678431).
The MIT terms and copyright are unchanged.

The move to `2.2.0-edge.44` takes the fix for certificates refused on Linux
(DashyNMS/core#229). With .NET 11, Core reported them as a failed connection, so the
server couldn't say that a certificate wasn't trusted. It pins the standalone server
and Shared's minimum, and aligns all four `shared-checks.yml` entries. Core's API is
unchanged. The package records source commit
`2e8f6771b7aef80924520de5aac5bdc341c5b8be`, matching the successful
[Core edge build](https://github.com/DashyNMS/core/actions/runs/52810527889).
The MIT terms and copyright are unchanged.

The move to `2.2.0-edge.50` takes Core's network-wide BGP, OSPF and VRF reads
(DashyNMS/core#221), which `routing_overview` uses. It pins the standalone server and
Shared's minimum, and aligns all four `shared-checks.yml` entries. The builds between
add poller, dependency, port and backup APIs that nothing here calls. The package
records source commit `88dbcd34290703fdb5c28a250c19c97e8e116b30`, matching the
successful [Core edge build](https://github.com/DashyNMS/core/actions/runs/53011728056).
The MIT terms and copyright are unchanged.

The move to `27.1.0-edge.55` takes Core's port groups (DashyNMS/core#207), which
`port_groups` uses, and its new number: releases are numbered by year, and the jump
from 2 to 27 isn't an API change. It pins the standalone server and Shared's minimum,
and aligns all four `shared-checks.yml` entries. A host has to take Core 27.1.0 with a
Shared package built from this pin. The builds between add device group, maintenance,
backup and poller group APIs that nothing here calls. The package records source commit
`90d1cfb8a42edbcb3d80453cc44da7a271ed0689`, matching the successful
[Core edge build](https://github.com/DashyNMS/core/actions/runs/53273293955).
The MIT terms and copyright are unchanged.

#### Publication

Every channel builds and smoke-tests the multi-platform image into an OCI archive
before Shared publication. The archive has one canonical version reference so
Skopeo can select it unambiguously. Channel aliases are added only during
publication. `image-publish.yml` copies that archive to GHCR without
rebuilding, preserving its digests, SBOM and provenance. Edge builds share one
workflow concurrency group, so the `edge` image tag never moves back.
They queue without cancelling an in-progress publisher.

Edge, nightly and release builds on protected `main` whose `verify` and
`core-compatibility` jobs pass run the `publish` job; pull requests never reach it. It holds the only write token
(`packages: write`, plus `id-token`/`attestations: write` for the attestation) and:

1. downloads the package from the same run and runs
   `scripts/verify-shared-provenance.py --for-publication`, with the expected source
   values taken from the run's own Actions context, then checks the SHA-256 against
   the verify job's output;
2. creates a GitHub build provenance attestation for the exact `.nupkg`
   (`gh attestation verify <file> --repo DashyNMS/mcp` checks it);
3. accepts an existing version only after verifying its attestation and source commit,
   or pushes it to `https://nuget.pkg.github.com/DashyNMS` **without**
   `--skip-duplicate`, so an unexplained existing version fails the job;
4. downloads the new or accepted package through the feed and fails unless the bytes
   match the verified package, then checks
   the package is public and linked to `DashyNMS/mcp` (`scripts/verify-published-shared.py`).
   The token is only ever sent over HTTPS to `nuget.pkg.github.com` and
   `api.github.com`, whatever download URL the feed's service index advertises;
   storage redirects are followed without it.

Re-running a failed publish job fails provenance verification on purpose, because the
verify job recorded another attempt. Run the build again by hand: an edge or nightly takes a new version, and a release keeps a package
that was already published from its commit.

What this does and does not guarantee:

- GitHub Packages rejects a second push of an existing version, and this workflow
  never deletes or overwrites one. That is feed behaviour, not storage immutability:
  an organisation package administrator can still delete a version. Consumers should
  pin the exact version and verify its hash or attestation; a NuGet lock file
  (`RestorePackagesWithLockFile`) records the content hash and fails on change.
- The attestation binds the package digest to this workflow, commit and run. It does
  not prove review quality; the protection flag reflects Actions context, not an
  audit of the branch rules.
- The package is linked to this public repository, so it should be public, like
  `DashyNMS.Core`, and mobile's `GITHUB_TOKEN` with `packages: read` can restore it.
  New GitHub packages can start private, and GitHub has no API to change a
  package's visibility, so the workflow cannot fix it. If the first publish job
  fails on visibility, an organisation owner sets `DashyNMS.Agent.Shared` to public
  in its package settings (this cannot be undone), then starts the build again by
  hand. Edge and nightly builds get a new version. A release keeps an existing
  package only after verifying its attestation, source commit, feed bytes and
  consumer access. Do not pin a version until its publication checks pass.
- The visibility check fails closed. GitHub documents the packages REST API for
  classic personal access tokens only, so the Actions token may be refused package
  metadata. Then the job checks anonymously instead: a private package's page is a
  404 to a signed-out visitor, and a public linked package's page redirects to
  `github.com/DashyNMS/mcp/pkgs/nuget/DashyNMS.Agent.Shared`, as Core's does to
  `DashyNMS/core`. That relies on GitHub's web routes rather than a documented API;
  any other answer fails the job. A mobile restore is still the final check.

The smoke consumer references the actual Core ILibreNmsClient type used by the Shared package's
factory, traverses resolved package dependencies and rejects Agent/MCP dependencies.
It verifies the nuspec dependency group, MIT licence expression, readme declaration and content,
and allows only the expected Shared DLL under package asset directories. This checks
the resolved .NET graph, not dynamic loading, dependency safety or mobile behaviour.
Source embedding was removed. This project adds no explicit SourceLink package or
symbol-package pipeline. The .NET SDK may supply SourceLink support implicitly;
this check does not inspect PDB source mappings or prove source debugging works.
Repository metadata alone does not establish that support.

The Core dependency check accepts NuGet's equivalent bare minimum version and
`[version, )` range encodings, while the clean restore must resolve the pinned
baseline exactly. The archive check allows only known packaging metadata, licence, notices,
readme and the Shared DLL; unexpected files and duplicate entries fail. Expected
CLR assembly version comes from `SHARED_VERSION`, rather than a fixed version.
A future stable Shared release must first choose and verify a stable Core baseline.
The current prerelease Core dependency is intentional for CI packages and may
produce NU5104 when packing a stable Shared version. Do not suppress that warning
or declare a stable release ready while the dependency remains a prerelease.

Before mobile pins a version, confirm in mobile CI that its existing `packages: read`
token restores that exact published version through mobile's `DashyNMS.*` feed
mapping. MCP's own restore cannot prove mobile's access. Never ship a local checkout
reference.

Still outstanding for mobile #596: source/binary compatibility of Agent type
forwards, schema parity, mobile generation races, the shared fixture bundle,
Release iOS trimming/AOT and Android runtime/performance. Keep mobile #596 open.
Mobile redistribution must include the Shared package's LICENSE and the licence texts of Core
and its dependencies.

All builds, tests, pack/restore, compatibility and publication run in CI only.

### Shared network overview

`NetworkOverview` in Agent.Shared owns overview counts, optional-source failures and
bounded detail selection for MCP and mobile (DashyNMS/mobile#600). MCP retains its
JSON field names; in-process hosts consume `HostNetworkOverview` typed results.
Devices remain required. Alerts, ports and system failures retain other sources
and expose only fixed categories. Alert row shaping is shared with `OpenAlerts`.
The NetworkOverview synthetic fixtures cover a complete and a refused-ports case.

### Device sensors for host-owned clients

`DeviceSensors` (namespace `DashyNMS.Agent.Health`) is one device's sensor readings, judged as
desktop's Health tab and MCP's `device_sensors` judge them, for DashyNMS/mobile#603.
`SensorSource` and `SensorReading` moved into the Shared package with it, and Agent forwards
them, so `health_overview`, `device_details` and `graph` keep using the same assessment and
fallback. `device_sensors` runs the operation; MCP keeps its JSON shape, type filter wording and
byte cap. The result carries:

- the redacted device summary;
- every matching reading, critical, then warning, then ok, then unknown, then by class,
  description and sensor ID, so the network-wide list and the device-by-device route agree;
- for each reading its value (null for no reading, never a zero), unit, limits, state and a
  `SensorAssessment` saying what the state was judged against: no reading, no limits, the
  sensor's own limits, Core's default thresholds, or a state definition. A reading with
  nothing to judge it by is unknown, never ok. `Assessment` is left out of MCP's JSON;
- totals (critical, warning, ok, unknown) and counts by class;
- whether the readings came device by device because the network-wide list was refused.

Thresholds come from the host's AgentOptions, captured before reads; omitted choices
use Core's defaults. The MCP host accepts the threshold environment settings listed below.
App consumers must pass their settings when creating each lookup set. `HostDeviceSensors` is the safe boundary through `HostBoundary`. Unlike search and
open alerts it takes the host's transport as well as its client, both bound to the same
connection, because the per-device health routes aren't in Core's client yet. It reads
`devices`, `resources/sensors` and, only after that list is refused, the device's sensor
health routes (never processors, memory pools or storage). A device the list doesn't hold
is `InvalidRequest`; there is no partial success. Optional sensor definitions should be a
read-only store, as desktop gives MCP. `Fixtures/DeviceSensors` holds the shared synthetic
fixture, and `SharedDeviceSensorsHttpFixtureTests` serves it over loopback HTTP to both adapters.

## Host sensor thresholds

`AgentOptions` accepts Core's `DbmThresholds`, `SignalThresholds`,
`TemperatureThresholds`, `FanSpeedThresholds` and
`OverrideSensorLimitsWithAppThresholds`. `HostDeviceSensors.Create` has an
options overload. Both MCP sensor tools use Core's `SensorCategoryRegistry`
with these settings. Omitted settings preserve the previous defaults.

The standalone server accepts finite invariant-culture numbers in:

- `MCP_DBM_WARNING_THRESHOLD`, `MCP_DBM_CRITICAL_THRESHOLD`,
  `MCP_DBM_IGNORE_AT_OR_ABOVE`, `MCP_DBM_IGNORE_AT_OR_BELOW`.
- The same suffixes under `MCP_SIGNAL_`.
- `MCP_TEMPERATURE_LOW_CRITICAL`, `MCP_TEMPERATURE_LOW_WARNING`,
  `MCP_TEMPERATURE_HIGH_WARNING`, `MCP_TEMPERATURE_HIGH_CRITICAL`.
- The same suffixes under `MCP_FAN_SPEED_`.

`MCP_OVERRIDE_SENSOR_LIMITS` is false by default. When true, app thresholds
replace sensor limits for Core's supported classes. Invalid numbers and
inconsistent bounds fail startup. No app settings file is read.

### Complete device health for hosts

`DeviceHealth` and `HostDeviceHealth` expose `device_health` as typed results.
The MCP adapter uses that same operation and keeps its JSON fields, caps and
source-specific failure wording. Hosts receive the summary, data, exact location
filter and source-qualified alert groups separately. `HostDeviceHealth` replaces
individual source errors with fixed messages; a failed source stays in
`Unavailable` and must never be interpreted as an empty or healthy source.

The operation reads the device list, `devices/{id}`, maintenance, open alerts,
processors, memory, storage and that device's ports. A failed individual read
keeps the other sources, and a failed fresh device read uses the listed device.
Disposing the host cancels pending waits and refuses subsequent reads. Hosts
must discard results on connection-generation changes, as for device search.

Device health rejects a fresh response with another device's ID and marks a
missing fresh response unavailable before falling back to the listed device.
Recovered alerts are excluded before grouping. This intentionally corrects
MCP's previous edge case when an open-alert endpoint returned recovered rows.

### Groups and locations for hosts

`GroupsAndLocations` owns the existing MCP lookup's device-derived location
counts and independent group read. `HostGroupsAndLocations` returns fixed
failures and explicitly marks unreadable groups while keeping locations.
Group and location records keep exact `FilterName` values as host metadata,
excluded from serialised model data. Display names are redacted. The reviewed
reads are the device list and device groups. Hosts retire the operation on
connection changes, apply presentation budgets and count omitted rows.

### Maintenance in device search

Search checks maintenance sequentially for the returned page only, at most
`DeviceSearch.MaxMatches` requests. `UnderMaintenance` is true or false when
read successfully and null when the read fails. Active maintenance takes
precedence in the typed state and MCP's status word, including brief rows.
Filtering and ranking still use the original reported status before paging.
Caller cancellation propagates; an individual failed maintenance check leaves
that row's reported state intact. The shared search fixtures record the extra
requests and distinguish failed checks from known inactive maintenance.

### Device status words

Every tool's device `status` comes from Core's `ReportedState` through
`DeviceSummary.StatusOf` (#121): `up`, `down`, `disabled`, `ignored` or
`unknown`, plus `maintenance` on search rows whose maintenance read says so.
Before, it came from Core's compatibility flags, which read an omitted flag as
false and know nothing about ignoring. A device whose response left out
`status`, `disabled` or `ignore` was called `down` (or `up`), and an ignored
device read as `up` or `down`. Core decides precedence: disabled, then a missing
`disabled` flag (unknown), then ignored, then a missing `ignore` or `status`
flag (unknown), then up or down.

- `find_device`: brief and verbose records, and the `status` filter, which now
  also takes `ignored` and `unknown`.
- `network_overview`: each device is counted once (`up`, `down`, `disabled`,
  `ignored` and the new `unknown` add up to `total`). Only devices reported down
  reach `down_devices` and `most_down_by_location`.
- `list_groups_and_locations`: each location's `down` counts only devices
  reported down; the new `ignored` and `unknown` counts sit beside it.
- `active_alerts` and `alert_details`: `device_status`.
- `device_health`: the summary says "Device state wasn't reported" rather than
  calling such a device up or down.

**Breaking change.** MCP clients that expect only `up`, `down`, `disabled` or
`maintenance` in `status` must accept `ignored` and `unknown`. For Shared hosts,
`OverviewDeviceCounts` and `ScopeLocation` gain positional parameters
(`Unknown`; `Ignored` and `Unknown`), and `OverviewDeviceCounts.Disabled` and
`Ignored` no longer overlap `Up` and `Down`. `DeviceSummary.Status` now agrees
with `DeviceSummary.State`; hosts that read `State` need no change. Maintenance
still needs a call per device, so overview and location counts don't include it.

### Alert details and rules for hosts

`AlertRules` executes both `alert_details` and `alert_rules`; MCP keeps its
schema and formatting, including the string or object `applies_to` field.
The typed rule row uses `RuleApplicability`, with `AllDevices` and typed
`Targets`, so app hosts never inspect anonymous JSON. The request's verbose
flag controls notes and procedures as in MCP. Rules retain the existing
name, open and raised sorts, paging and unavailable-source list.

`HostAlertRules` returns fixed failure categories and fixed partial-source
messages. Its detail request can require an `AlertSource`; a mismatched
returned source or ID fails rather than opening another object with the
same number. The result includes the source-qualified `Identity`. A failed
history or rule read is marked unavailable and must not be presented as a
complete history or a known absent rule. Dispose it when the captured
connection retires. `Fixtures/AlertRules` contains the synthetic HTTP bundle.
The existing MCP tests continue to hold independent expected fields.

The shared dependency closure now includes the fleet cache, time window,
timeline and alert occurrence helpers. Cached fleet reads check cancellation
before returning cached data and before storing a completed fetch, so a late
cancelled response cannot populate that cache.

### Ports and topology for hosts

`PortStatus`, `DeviceNeighbours` and `TraceEndpoint` now own the execution
behind the corresponding MCP tools. MCP keeps its schemas, field names,
ordering and caps. Host requests use a visible device ID rather than a name;
hosts resolve names with the shared resolver. Port matching retains its ID,
exact-text and partial-text tiers, refusing ambiguity. Neighbours include
reverse-only links and distinguish a known remote device from an unmonitored
hostname. All network-supplied display strings are redacted.

`HostPortLookups` owns one connection's directory and fleet caches. It returns
fixed failure codes and partial-source notices, cancels waits when disposed,
and refuses later cached reads. Its reads are the device list, that device's
ports and links, fleet links and VLANs, ARP lookups, FDB lookups by a validated
MAC or IPv4 address, and bounded per-device FDB/port reads. Raw writes are
never required. Mobile must review these paths in its transport allowlist.

Endpoint tracing reports stored observations, never ownership. The typed
result retains per-MAC omissions and source notices in `Observations`, even
when MCP's multi-MAC projection leaves them out. Host formatters must show
those limitations and count their own presentation omissions. Synthetic
`Fixtures/PortLookups` covers port rates, reverse neighbours and an edge-port
trace over HTTP; existing MCP tests retain the broader ambiguity/cap cases.

`port_status` also reads `ports/{id}?with=statistics` for the port it picked, and
no other operation reads statistics (#221). `PortReading.Discards` keeps each
direction apart: a missing direction wasn't reported, and `CounterReset` means
the last poll's count is unknown. Neither is zero. A failed read leaves the
rest of the port and lists `discards` under `Unavailable`.

### Device detail sections for hosts

`DeviceDetails` owns `device_details` execution and returns typed optional
sections for inventory, VLANs, FDB, ARP, PoE, wireless, routing, availability
and addresses. MCP uses the same operation and retains its section aliases,
default selection, field names, ordering, per-section paging and notices.
`ReturnedSections` and `SectionTotals` are host metadata outside MCP's data,
so hosts can count rows omitted by presentation budgets without parsing JSON.
A successful empty section stays distinct from a failed or unrequested one.

`HostDeviceDetails` returns fixed failure codes and source notices. It owns
no transport, cancels pending waits on disposal and refuses later cached
reads. The reviewed routes are the device list and, only for requested
sections, device ports, VLANs, inventory, FDB, ARP, sensor/health routes for
PoE, wireless sensors, routing resources, availability and device IPs.
Hosts must review those reads in their endpoint allowlist and discard replies
from retired generations. All network-supplied display strings are redacted.
`Fixtures/DeviceDetails` covers the sections over loopback HTTP; existing MCP
field expectations remain, with additional host paging and refusal checks.

The `transceivers` section (#221) is read only when asked for, from
`devices/{id}/transceivers`, the device's ports and its sensors, joined by Core's
`TransceiverModules`. Null `Readings` means they couldn't be read or matched to one
module, and an empty list means the module has none. `UnmatchedReadings` keeps the
module readings of any type that can't be given to one listed module. `Shorter()` cuts every
paged list in the answer to one length and moves `next_offset` with them, for a host with a size limit. LibreNMS before 26.12 has no
module route, which `None` says. Hosts pass `AgentOptions` to `Create` so readings
are judged by their own thresholds. `Fixtures/Diagnostics` covers modules, fleet
optics, discards and missing PoE history, and is small enough for a host to copy.

### Fleet rankings and health for hosts

`FleetRankings` owns `top_interfaces`, `top_errors` and `top_devices`, using
Core's ranking functions over the same filtered port snapshot as MCP. Typed
results retain `CandidatesTotal` and `PortsChecked` outside MCP's data, so a
compact formatter can count matches left out of the requested top list.
`HostFleetRankings` has fixed failures and retires all cached reads on disposal.
Its reads are devices, fleet port status, device groups and group membership.

`HealthOverview` owns `health_overview`, including scope, paging, problem-first
ordering, class totals and bounded per-device fallback. Its host factory
captures thresholds before any asynchronous read, through Core's own evaluator.
`HostHealthOverview` returns fixed failures and includes full sensor totals and
`DeniedDevices` outside MCP's data. Hosts must show denied-device counts rather
than presenting partial coverage as all devices. Reads are devices, groups and
memberships, fleet sensors, or the existing restricted per-device sensor health
routes after fleet access is refused. Definitions may be supplied read-only.

Both adapters keep MCP's output and use host-owned connections and deadlines.
For dBm, each row has `Optical` (#221): the headroom Core's `OpticalFleet` ranks by,
where the limits came from and whether the value means no light. `HealthOverviewData.Optical`
counts what couldn't be judged, so "nothing concerning" never covers an optic without a reading.
`Fixtures/FleetRankings` covers HTTP parity, independent rankings and health
counts. Shared-only tests cover changed thresholds for dBm, signal, temperature
and fan speed, mutation after capture, and sensor-limit override on and off.

### Routing for hosts

`RoutingOverview` owns `routing_overview` (#43). It reads BGP, OSPF, OSPFv3 and VRFs for the
whole network in one request each, plus the device list, and the port list only when a
neighbour with something wrong has a port to name. Core's `RoutingFleet` decides what's a
problem and the order, so answers agree with the apps' Routing pages. A source that can't be
read leaves its list and totals null and is named in `Unavailable`; a host must show that
rather than an empty list. An answer over the size limit is re-cut as shorter pages from what
was already read.

### Port groups for hosts

`PortGroups` owns `port_groups` (#238). LibreNMS has no totals for a port group, so they're added up here
from each port's last polled rates, over the ports that are up. A port on a device that's down is
`device_down`, as the port's own state is as old as the last poll. The list reads the ports of the
groups on that page only, one request each, and their state from the shared port list, which is up to a
minute old. One group reads its own ports, whole. A count or total is null when it couldn't be read, and
LibreNMS gives the same answer for a group without ports as for one whose ports this account can't see, so
a host must say "no ports you can see".

### Wireless for hosts

`WirelessOverview` owns `wireless_overview` (#44), over one `WirelessSource` for each connection.
LibreNMS only lists wireless readings by device, so the source chooses devices with Core's
`WirelessFleet`, as the apps do: one of each OS, then every device of the OSes that answered with
readings, and any LibreNMS types as wireless. When a probe can't be read, up to two more of its OS are
asked; if none can, the rest of that OS isn't read or counted, so `Missing` is the least there may be.
An OS without readings is asked again after an hour.
A device whose OS neither its probe nor its type gives away is missed, as it is in the apps.
Readings are kept for five minutes, so pages agree and a read that ran out of
`AgentOptions.SensorSweepBudget` carries on. Known wireless devices are read before any probe, and
ones that were cut off wait next time until both are done. No device gets more than a quarter of the budget, so a few that hang
can't starve the rest. Without a budget it reads every device, so a host needs
its own deadline. `Missing` counts devices that were refused, failed or weren't reached; a host must
show it. It's an error, not an empty answer, when nothing could be read. A device that's down has no
numbers, and isn't in the totals for access points and clients, unlike in the apps.

### Poller status for hosts

`PollerStatus` owns `poller_status` (#44). It reads the pollers, poller groups, every device's last
poll and the overdue ones in one request each, plus the device list. Core's `Poller.IsReporting`
decides when a poller is silent, against the real clock. LibreNMS records a poll only when the device
answers, so every device that's down looks overdue: those are `device_down` and never count against a
poller. `KeepingUp` is false when a device that's up is overdue, a poller is overloaded, a group with
devices has no reporting poller, or every poller is silent. It's null when nothing is known to be wrong
but something couldn't be read. An overdue device whose own status isn't known is `status_unknown`, never
assumed up. Without the full log, known overdue devices are still listed but the totals are null. Plain pollers and queue workers don't say which groups they serve, so
with any of those no group is called unserved.

### Device dependencies for hosts

`DependencyLookup` owns `device_dependencies` (#53). It needs only the device list, which carries every
device's parents. Core's `DeviceDependencies` holds the tree, as in the apps. A device is
behind a fault when every parent is down, which is Core's `IsUnreachable` with two differences: an ignored
device still counts by its status, and a parent that's disabled, hidden from the account or without a
status makes the fault `unknown`, unless another parent is known to be up: then it's the device's own. `if_down` takes the parents' state now into account, so a second
parent that's already down is no other path, and devices in a loop don't keep each other up. A device with
neither parents nor dependents was never set up, and a host must not show that as "nothing affected". It's
an error, not an empty answer, when the device list leaves parents out.

### Firmware vulnerabilities for hosts

`FirmwareVulnerabilities` owns `firmware_vulnerabilities` (#220): scope, coverage,
the order findings are ranked in, paging and wording. It reads an
`AdvisorySnapshot` from an `IAdvisorySource` and never starts a check, so asking a
question can't send anything to NVD or CISA. The device list is read with the
caller's own connection and decides what's in the answer. A stored result for a
device it doesn't list is dropped, and a listed device without one counts as
`unavailable`.

| Host | Where the snapshot comes from |
| --- | --- |
| In process (Mobile) | `HostFirmwareVulnerabilities.Create(client, () => service.Snapshot, time)`, one per connection, disposed on switch or sign-out |
| Desktop's bundled server | The app's cache, read for each call and never written (`AppAdvisorySource`) |
| Standalone server | Its own hourly schedule, once `MCP_VULNERABILITY_CHECKS` accepts the disclosure (`AdvisoryChecks`). Core asks about each version at most daily |

The app that starts a bundled server sets these. They aren't for people to set, and an
incomplete set is ignored:

| Variable | Value |
| --- | --- |
| `DASHYNMS_ADVISORIES_DIRECTORY` | The data directory given to `AdvisoryRefreshService` |
| `DASHYNMS_ADVISORIES_ACCOUNT`, `DASHYNMS_ADVISORIES_CONNECTION` | The account and connection IDs given to it: opaque, never a credential |
| `DASHYNMS_VULNERABILITY_DEFINITIONS_DIRECTORY`, `DASHYNMS_VULNERABILITY_DEFINITIONS_SETTINGS` | The two `VulnerabilityDefinitionPaths`, so the server maps firmware to products as the app does. Without them it uses the definitions bundled with Core |

The cache is Core's private format, so the app and its bundled server should be built
on the same Core version. The server reads a file it can't parse as checks being off.

A result keeps apart what's easily run together. `match` is `potential` or
`uncertain`, never "vulnerable". `known_exploited` is CISA's statement about the CVE.
`affected_versions` is NVD's published range, never a fixed version. `coverage`
counts every device in scope once, so "no known matches" always comes with how many
devices that covers. `Shorter()` halves a page for a host with a size limit and moves
`next_offset` with it.

### Historical events, changes and alerts for hosts

`DeviceEventHistory`, `NetworkEventHistory`, `RaisedAlerts` and `WhatChanged`
now own the historical operations MCP runs. They retain time-window parsing,
filters, event/alert/outage merging, occurrence reconstruction, ordering, caps
and paging. `EventWindowInfo` reports coverage; a log that reaches its read
cap inside a requested window does not claim the whole window was read.
Historical alerts include recovered occurrences, with nullable `StillOpen`.
Typed results additionally expose rule-name and open-status source failures
that MCP's existing projection leaves implicit. They must not be read as a
known severity or a known empty open set by host formatters.

`WhatChanged` accepts the host's Unimus and Graylog clients, which may be
unconfigured. It preserves config text full/summary/off policy and private-key
redaction, and its Graylog count covers the requested window, including one
that ended in the past, with Core's window rules. `LinesAre` says which messages it
shows and `WhyNone` why a count of zero may only mean they weren't kept (#221). `HostEventLookups` maps errors to fixed codes or source notices,
cancels pending waits on disposal and refuses later cached reads. No client,
credential or environment configuration is created by the shared operations.

The reviewed LibreNMS reads are devices, event and alert logs, outages, rules,
open alerts, groups/membership and optional device IPs for Graylog matching.
Optional reads are Unimus devices/backups/diffs and Graylog search. Hosts
supply deadlines and immutable connection generations and discard old replies.
`Fixtures/EventHistory` covers HTTP parity, recovered historical alerts and a
busy incomplete window. MCP's independent existing expectations remain.

### Graylog search for hosts

`LogSearch` now owns `search_logs` execution over the host's Graylog API.
MCP retains its schema, window-edge counts, phrase/level/stream filtering,
device address matching, ordering, top values and deep-paging sample notices.
Typed results additionally report `SampledMessages`, `NewestRead` and
`LinesOmitted` for compact formatters. Counts and top values must be described
with the sample coverage rather than as an exhaustive set of messages.

`HostLogSearch` returns fixed failures and retires pending and cached reads
on disposal. Hosts control configuration, credentials and certificate trust;
no environment variables are read. The reviewed routes are Graylog streams
and relative search, plus LibreNMS devices and optional device IPs for matching.
The host must offer this tool only when its own Graylog connection is ready.
`Fixtures/LogSearch` exercises Core's real Graylog client over loopback HTTP.

Log text is redacted before line shortening as well as MCP's final rendering.
This intentionally strengthens the previous cut-before-redaction path when a
secret spans the line limit. Ordinary output and caps are unchanged. Optional
service exceptions map to fixed refusal, not-found, timeout or unavailable
categories without returning their server text.

### Unimus config tools for hosts

`ConfigLookups` owns `config_backup`, `config_diff` and `recent_config_changes`
execution. MCP keeps its schemas, device matching, bounded backup lookup,
page sizes, stale notices, diff cap, scope filters and concurrency limit.
Typed results include backup and line totals. Recent changes additionally
report checked and unreadable device counts, including unreadable notices
left outside MCP's five-notice cap, for compact formatters to state coverage.

`HostConfigLookups` accepts the host's Unimus client and config-text policy,
returns fixed failure codes and unreadable-device notices, and retires pending
and cached reads on disposal. Full mode returns redacted text, summary mode
returns counts without config text, and off mode refuses all reads before
accessing either service. Redaction runs before config pagination; diff private
key bodies are masked before trimming and all diff text is then redacted.

Reviewed reads are LibreNMS devices/groups/memberships and Unimus devices,
backups, latest backup and diffs. Host settings, credentials, certificate trust
and deadlines remain host-owned. `AgentOptions.UnimusMyDomain` accepts the
host's optional discovery domain for Core's existing address candidates. It
applies to individual backups/diffs, WhatChanged and scoped recent-change
correlation. The standalone server sets it from `UNIMUS_MY_DOMAIN` (#157), so a
host such as desktop can pass its saved Unimus discovery domain. Unset or blank
leaves it null, preserving the earlier matching exactly. Leading dots and one
trailing dot are dropped, as mobile does. Any other value that isn't a DNS name
(dot-separated letters, digits, hyphens and underscores) stops startup with a
fixed line that doesn't quote it, in case a token was pasted into the wrong
variable. It's accepted without Unimus configured, so a host can pass its
setting unconditionally. HTTP regressions use a short LibreNMS hostname whose
Unimus address needs that suffix, with and without the host setting;
`UnimusDiscoveryDomainStdioTests` repeats them through the real server over
stdio for backups, diffs, scoped recent changes and `what_changed`, in full,
summary and off modes, and checks a malformed value stops startup.
`Fixtures/ConfigLookups` exercises Core's real Unimus client over HTTP with
full/summary modes, redaction and request parity. Existing MCP tests retain
independent bounds and stale-data checks.

### Graphs for hosts

`GraphLookup` owns `graph` execution for device, port and sensor graphs. MCP
keeps its schema, aliases, spans, selection rules, PNG request and separate
image content block. The typed result returns Core's `IntelligenceImage`,
redacted metadata, omitted type counts and failed listing names. A partial
type listing must not be described as a complete inventory by host formatters.
Pixels remain unredacted, including legends.

`HostGraphLookup` returns fixed failures, treats LibreNMS's HTTP 200 denial
image as refused, and retires pending and cached reads on disposal. Hosts
supply the immutable client/transport, trust and deadline. Reviewed reads are
devices, device ports, sensor/health reads for sensor selection, graph listings,
and the selected graph's PNG or small-image SVG permission probe. Images are
bounded by Core's `IntelligenceImage.MaxBytes`, including a bound before base64
decoding. This intentionally rejects images MCP previously returned above the
Core image limit. A port's PoE graph (`port_poe`) exists only where LibreNMS polled PoE
for that port. Without it the result has no image and says so in `NoHistory`, which
isn't zero watts (#221). `Fixtures/Graphs` covers HTTP parity, image bytes and denial;
CI also checks the encoded-size limit. Mobile separately decides whether its
model accepts images and how to persist them with a chat.

Graph listing failures remain distinct from absence. If a partial listing
cannot establish whether the requested type exists, the result has no image,
an explicit unknown notice and the failed listing names. A complete successful
listing can establish absence. If every listing fails, the host gets a source
failure, including refusal or timeout where established, rather than an invalid
request. MCP uses the same uncertainty notices and source-failure messages.

Typed VLAN sections are absent when their source failed, rather than empty with
a zero total. Alert detail history has an unknown previous-firing count and an
explicit availability flag when the log failed; its summary never calls that a
first firing. These failure-case corrections also apply to MCP. Typed rule
applicability retains each target's ID and redacted name; MCP continues to
project the same name strings, including when names are duplicated.

Config diffs track recognised XML secret elements on each side through common
lines before selecting and capping changed lines. Bodies remain redacted when
their tags are unchanged or outside the displayed diff.

MCP image responses retain failed graph-listing names and explicitly describe
the available types as incomplete when an image was still found.

With `GRAYLOG_MATCH_ANY_ADDRESS=true`, a failed interface-address read fails
`search_logs` instead of searching fewer addresses. `what_changed` keeps its
other sources and reports the Graylog section unavailable without a count.

Severity-filtered historical alerts fail as unavailable when rule severities
cannot be read. Unfiltered history retains occurrences and describes severity
or open counts as unknown when the corresponding source failed.

Sensor assessment metadata distinguishes sensor limits, host thresholds and a
mix of both. Partial device limits can use host fallback bounds. dBm and signal
always use host sentinel bands, so their sensor limits yield a mixed assessment.
Core still evaluates severity; MCP's serialised readings remain unchanged.

Shared-package CI also compiles a small consumer against the pinned Agent revision
before `DeviceResolver` moved, then runs that unchanged consumer with the current
Agent and Shared DLLs. This checks binary type forwarding for the resolver and its
nested candidate API; a fresh source build against Shared would miss that failure.

A failed event log, alert log or outage read makes the common history window
incomplete with unknown coverage (`CoveredSince = null`). Successful sources'
entries remain available, and the summary explicitly reports unknown coverage.

`what_changed` leaves `ConfigChanged` unknown when Unimus has no backups or a
version began in the window without an earlier backup to compare. It reports
the missing baseline while retaining usable LibreNMS and Graylog results.

Config-diff XML context tracks comments and CDATA independently on both sides.
A tag shown as comment or CDATA text cannot terminate secret-body redaction.

Review corrections preserve source uncertainty in additional host and MCP paths:
maintenance failures leave the flag unknown; endpoint traces retain ARP, VLAN
and link failures, including multi-MAC projections; fleet-sensor refusal is a
refusal rather than invalid input. Routing-only device details resolve interface
names, and continuation instructions use unfinished sections' next offsets.

Alert detail history locates the requested occurrence from its state-change
time before counting earlier firings. If it cannot identify that occurrence,
the earlier count is unknown. `what_changed` reads up to 20 pages of 10 backup
versions to cover the window and a preceding version. A capped search without
a comparable change remains unknown instead of reporting no change.

XML diff redaction carries unfinished tags and quoted attributes across lines.
It bounds retained tag text and nesting depth, and masks all subsequent text
when those bounds are exceeded rather than resuming with unknown context.

XML processing instructions remain opaque until `?>`, including across lines.
Tag-like content inside them cannot alter the secret-element context.

Plain-text less-than operators followed by whitespace or a number do not open
XML tag state, so common shell lines do not hide unrelated diff changes.

A second unescaped `<` inside an unfinished tag is treated as unknown syntax.
Diff masking then keeps subsequent text hidden, including when the first tag
was a common non-secret line, so a later secret opener cannot be discarded
while its body remains visible.

## Repository standards

See [Repository standards](REPOSITORY-STANDARDS.md) for security gates, shared
policy ownership, contribution files and the procedure for updating copied helpers.
