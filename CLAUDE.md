# New Relic .NET Agent

Profiler-based APM agent for .NET Framework and .NET Core on Windows and Linux.
A native C++ profiler injects IL into JIT-compiled methods; the managed agent
core collects telemetry and ships it to the collector.

Sub-docs (read when working in that area):
- [src/CLAUDE.md](src/CLAUDE.md) — agent/profiler/extensions internals
- [build/CLAUDE.md](build/CLAUDE.md) — build, packaging, release
- [tests/CLAUDE.md](tests/CLAUDE.md) — unit + integration test layout

## Solutions

- **FullAgent.sln** (repo root) — primary. Builds managed code; emits
  platform-specific `src/Agent/newrelichome_*` directories. Use for almost
  all work.
- **Profiler.sln** (`src/Agent/NewRelic/Profiler/`) — native C++ profiler.
  Only needed when changing the profiler itself; otherwise consumed via NuGet.
- **IntegrationTests.sln** (`tests/Agent/IntegrationTests/`) — host-run
  end-to-end tests against real test applications. Requires a built
  FullAgent.sln (agent home directories must exist).
- **UnboundedIntegrationTests.sln** (`tests/Agent/IntegrationTests/`) —
  integration tests that require external infrastructure (databases,
  brokers, etc.). Start services first via
  `tests/Agent/IntegrationTests/UnboundedServices` docker compose.
- **ContainerIntegrationTests.sln** (`tests/Agent/IntegrationTests/`) —
  tests that run instrumented apps inside Docker containers; primary
  coverage for the Linux agent and container-specific scenarios. Needs
  Docker Desktop.

## Agent home directories

Building `FullAgent.sln` creates/updates these directories under `src/Agent/`.
Integration, unbounded, and container tests all read from them — so before
running any of those test solutions, (re)build `FullAgent.sln` first so the
test runs pick up your latest changes.

## Attaching the agent locally

.NET Framework:
```
COR_ENABLE_PROFILING=1
COR_PROFILER={71DA0A04-7777-4EC6-9643-7D28B46A8A41}
COR_PROFILER_PATH=<home>\NewRelic.Profiler.dll
NEWRELIC_HOME=<home>
NEWRELIC_LICENSE_KEY=...
```

.NET Core/.NET:
```
CORECLR_ENABLE_PROFILING=1
CORECLR_PROFILER={36032161-FFC0-4B61-B559-F6C5D41BAE5A}
CORECLR_PROFILER_PATH=<home>\NewRelic.Profiler.dll
CORECLR_NEWRELIC_HOME=<home>
NEWRELIC_LICENSE_KEY=...
```

Debug logs: `NEWRELIC_LOG_LEVEL=debug` → `<home>/logs/`. Profiler load
failures surface in the Windows Event Viewer.

### .NET Framework: non-IIS processes must be allow-listed

**The env vars above are not sufficient on .NET Framework.** The profiler
instruments only an allow-listed set of process names  -  `w3wp.exe` (or any
child of it), `WebDev.WebServer40/20.exe`, `inetinfo.exe`, `WaWorkerHost.exe`,
`WaWebHost.exe`, `WcfSvcHost.exe`. Anything else (a console host, a custom
service host, a test harness) is rejected and **the profiler unloads before
the managed agent ever starts**  -  so there is no `newrelic_agent_*.log` at
all, only a `NewRelic.Profiler.<pid>.log` containing:

```
This process (C:\...\MYAPP.EXE) is not configured to be instrumented.
This process should not be instrumented, unloading profiler.
```

Opt in with either:

```
NEW_RELIC_INCLUDED_APPLICATION_NAMES=MyApp.exe,Other.exe
```

or in `newrelic.config`:

```xml
<instrumentation>
  <applications>
    <application name="MyApp.exe" />
  </applications>
</instrumentation>
```

The env var wins  -  when set, the config `<applications>` list is not read
(`Configuration.h` `SetIncludedProcesses` returns early). Matching is
`EndsWith` on the full process path, so a bare exe name is fine. There is a
matching `NEW_RELIC_EXCLUDED_APPLICATION_NAMES` / `<application>` exclude
list.

Source of truth: `src/Agent/NewRelic/Profiler/Configuration/Configuration.h`
(`SetIncludedProcesses`, `ShouldInstrumentDefaultProcess`, `IsW3wpProcess`)
and `src/Agent/NewRelic/Profiler/MethodRewriter/ISystemCalls.h`
(`GetIncludedApplicationNames`).

**Debugging signal:** "profiler attached but no managed agent log" almost
always means this. Check for `NewRelic.Profiler.<pid>.log` in `<home>/logs/`
and grep it for `not configured to be instrumented` before looking anywhere
else. .NET Core/.NET has no such allow-list  -  `CORECLR_ENABLE_PROFILING=1`
is enough.

## How instrumentation works (short version)

1. CLR loads the profiler via `*_PROFILER_PATH`.
2. Profiler subscribes to JIT events and consults XML extension files under
   `src/Agent/NewRelic/Agent/Extensions/Providers/Wrapper/*` to decide which
   methods to rewrite.
3. Target methods get wrapped in try/catch/finally IL that calls
   `AgentShim.GetFinishTracerDelegate()` to start/finish a tracer.
4. Tracers record timing, errors, and segment data into the current
   transaction.

**Runtime extension layout:** at runtime, instrumentation XML and wrapper
DLLs live in `<agent-home>/extensions/` (and `extensions/netcore/` for
the .NET Core wrappers). The agent watches this directory and picks up
new or modified XML without a process restart — if new instrumentation
isn't taking effect, verify the files are actually present there.

## Configuration

Precedence: env vars > `newrelic.config` > server-side config > defaults.

**Editing `Configuration.xsd`** requires regenerating `Configuration.cs`
via `xsd2code` and restoring the license header — never hand-edit the
generated file. Exact command and caveats in
[src/CLAUDE.md](src/CLAUDE.md) under Configuration.

## Building and testing from the CLI

Build commands and traps: see the **build-dotnet-agent** skill.
Test commands per layer and infra state: see the
**run-integration-tests** skill.

**`IntegrationTests.sln` and `UnboundedIntegrationTests.sln` need VS MSBuild**
with publish flags; the `dotnet` SDK cannot build their legacy ASP.NET FW web
apps. Invocation: [tests/CLAUDE.md](tests/CLAUDE.md#building-the-solution).

**Linux target platform:** integration and unbounded tests also run on Linux.
There is no Linux solution file -- CI builds the test `.csproj` directly and
globs the test apps. Tests are selected with `-trait- Platform=WindowsOnly`.
See [tests/CLAUDE.md](tests/CLAUDE.md) under Target platforms.

**Extensions tests** (`NewRelic.Agent.Extensions.Tests`) build fine with
plain `dotnet build`, but `dotnet test` against the `.csproj` silently fails
via VSTestTask. Run against the built DLL instead:

```
dotnet test tests/Agent/UnitTests/NewRelic.Agent.Extensions.Tests/bin/Debug/net11.0/NewRelic.Agent.Extensions.Tests.dll `
  --filter "FullyQualifiedName~SomeTest"
```

**Unbounded integration tests** run against long-lived infrastructure
containers (`restart: unless-stopped`), so they normally stay up. Verify the
required service(s) are running before blaming the agent:

```
cd tests/Agent/IntegrationTests/UnboundedServices
docker compose ps
```

Start a missing one with `docker compose up -d <service>`.

## Analyzing agent and integration-test logs

Agent logs and integration-test `.testlog` files are huge (hundreds of KB) with
single lines tens of KB wide -- the `connect`/`agent_settings` payloads and the
`span_event_data` / `transaction_sample_data` / `metric_data` /
`analytic_event_data` harvests are base64 blobs and full JSON. Never raw-read,
`tail`, or wide-grep them; the bytes land in context and get re-billed every
later turn. Instead:

- Strip the payload noise into a slim file first, then work from it:
  `grep -avE 'span_event_data|transaction_sample_data|metric_data|analytic_event_data' big.testlog > /tmp/slim.log`
- Counts before content: `grep -c`, `grep -o` (matched token only),
  `sort | uniq -c`. Much is learnable without a full line -- skip-line count,
  wrapper-selection counts, `TraceContext/Accept/Success` presence.
- Cap line width on anything that may print a payload: pipe through `cut -c1-200`.
- Mind log level before concluding a line's absence means the event did not
  happen. The sender/SUT app is often at `debug` while the receiver is at
  `all`/finest, so finest-only lines ("Skipping HttpWebRequest header injection",
  `Segment start`) show for one app but not the other. Check `Log level set to`
  per pid first.
- When you only need a conclusion, hand the whole log to a subagent with a
  specific question rather than reading it in the main thread.

## Testing conventions

- **New/changed code in `Core` and `NewRelic.Agent.Extensions` must ship with
  unit tests in the same change (unprompted), targeting 100% reachable
  coverage.** Enforced by the `dotnet-unit-test-coverage` skill
  (`.claude/skills/`), which also tells plan-writing to bake this in. Wrapper
  projects are exempt (see below).
- Unit tests: `tests/Agent/UnitTests/` (NUnit primary, xUnit used in some
  places). Mocking is **JustMock Lite** (free tier) — interfaces and virtual
  members only. No sealed / static / non-virtual mocking. Design new code
  with interfaces and virtual methods so it can be mocked.
- **Wrapper projects** under `src/.../Extensions/Providers/Wrapper/*` have
  **no unit tests and should not** — they are covered by the Integration
  and Unbounded test solutions only. The `NewRelic.Agent.Extensions` project
  (shared helpers like `SqsHelper`) is the only Extensions-side code that
  is unit tested. When adding non-trivial logic to a wrapper — parsing,
  URI/version handling, header manipulation, data-shape transforms — lift
  it into a helper in `NewRelic.Agent.Extensions` and call it from the
  wrapper. That keeps the interesting logic unit-testable while the
  wrapper itself stays thin (match, create segment, delegate, finish).
- Integration tests: `tests/Agent/IntegrationTests/` — see
  [tests/CLAUDE.md](tests/CLAUDE.md). Adding or moving an integration
  test? Run its **CI selection check** (CI passes with zero tests selected).
- **Never use `InternalsVisibleTo`** in any production or test assembly.
  If a test needs to reach non-public code, refactor the production type to
  expose what's needed through a proper surface (interface, public helper,
  or a dedicated testable seam) rather than piercing encapsulation.

## AI attribution

- Commits with AI-generated code carry a `Co-Authored-By:` trailer for the
  tool. Never strip it.
- A PR body, issue, review, or comment that an agent posts under a person's
  account ends with a note that names the agent.
- A PR body includes the PR template's AI usage list with the matching box
  ticked, even when the body does not otherwise follow the template.

## GitHub workflows

Pinning rules for workflow `uses:` and `pip install` (CI-enforced) are in
[.github/CLAUDE.md](.github/CLAUDE.md).

## Working rules

- **Search before you write a helper.** Find an existing one first, and match
  how sibling code paths behave. A second copy drifts from the first.
- **No silent fallback.** In agent code, when a feature cannot work, turn it
  off, log the cause and the exception once, and never throw into customer
  code. One INFO startup line is acceptable when support needs it without a
  repro. In build scripts and tools, fail. A hidden fallback hides the cause
  from the customer and from support.
- **Agent specs.** When a change affects what the agent sends to New Relic
  (metrics, events, spans, attributes, collector protocol) or its
  configuration, an agent spec probably applies. Say in the PR whether one
  applies; a maintainer confirms which. The change conforms to it, or the PR
  says the spec needs an update. Do not cite spec files or their contents in
  this repo.
- **Denied commands.** If a command that `.claude/settings.json` denies is
  needed, ask the engineer to run it and say why. Do not work around the rule.

## Coding standards (repo-specific bits)

### C#

- Type aliases (`int`, `string`) — not `Int32` / `String`.
- Private fields `_camelCase`; public fields / properties / methods
  `PascalCase`; interfaces `I`-prefixed; locals `camelCase` with `var`.
- Class member order: fields → properties → ctors → methods → events.
  Fields grouped: const, static readonly, readonly, static, private, public.
- Explicit access modifiers on every declaration.
- Avoid multiple optional `bool` parameters — use overloads or named args.
- **File-scoped namespaces are required.** Block-scoped namespaces are
  configured as a **build error** — new and modified files must use
  `namespace Foo.Bar;` form.
- **Unused `using` directives fail the build.** Remove them before
  compiling; don't leave speculative imports in place.
- Use ordinal or invariant culture for string comparison and case conversion
  (`StringComparison.Ordinal`, `ToUpperInvariant`). The current culture
  changes results on some customer machines.

### Wrapper projects: prefer `VisibilityBypasser`

In `src/Agent/NewRelic/Agent/Extensions/Providers/Wrapper/*`, reach for
`VisibilityBypasser` before `MethodInfo.Invoke`, `GetMethods`, or the
`dynamic` keyword. It generates IL-compiled delegates via `DynamicMethod`,
avoiding boxing / `object[]` allocation / DLR overhead on hot paths.

Cache generated delegates per instrumented type (e.g., a
`ConcurrentDictionary<Type, Func<...>>`) so IL generation happens once per
type. Useful overloads:

- `GeneratePropertyAccessor<TResult>(ownerType, propertyName)`
- `GenerateParameterlessMethodCaller<TResult>(...)`
- `GenerateOneParameterMethodCaller<TParam, TResult>(assemblyName, typeName, methodName)`

When the owner type is only known at runtime, use
`t.Assembly.GetName().Name` and `t.FullName`; wrap the cache factory in
`try/catch` for missing members. `dynamic` / `MethodInfo.Invoke` are fine
only when no suitable overload exists *and* the call is not on a hot path.

### C++ (profiler)

- WebKit C++ style guide.
- Compact namespaces: `namespace NewRelic::Profiler::Logger { ... }`.
- `.clang-format` at the profiler solution root is authoritative.

## Agent skills

### Issue tracker

Issues are tracked in Jira (New Relic, project `NR`) via the Atlassian MCP;
the GitHub repo is a public code/PR mirror. External PRs are not a triage
surface. See `docs/agents/issue-tracker.md`.

### Triage labels

Canonical role strings used as-is as Jira labels. See
`docs/agents/triage-labels.md`.

### Domain docs

Single-context: one `CONTEXT.md` + `docs/adr/` at the repo root. See
`docs/agents/domain.md`.

