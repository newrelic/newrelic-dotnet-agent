---
name: verify
description: Run the proof that a change works before you open a PR or report work done. Use it every time you are about to create a PR or say a task is done, to pick the smallest proof for what changed and report the evidence. Before an ordinary commit a build is enough; do not use this skill for that.
---

# Verify a change

A starting point. Add or change a rule by PR, and show the failure or cost behind it in the PR.

Run the full proof before you open a PR or report work done. Before an ordinary commit, a build alone is enough.

## Pick the smallest proof

Use every row that matches the change. Each row names the skill or doc section that holds the commands.

| Change touches | Proof |
|---|---|
| `Core` or `NewRelic.Agent.Extensions` | Build `FullAgent.sln` and run the Core or Extensions unit tests filtered to the changed area (skill `build-dotnet-agent`); meet the coverage rule (skill `dotnet-unit-test-coverage`) |
| A wrapper or instrumentation XML | Build (`build-dotnet-agent`); run the one integration test class for that library (`run-integration-tests`); for an unbounded test, check its service container first (`run-integration-tests`) |
| An integration test added or moved | Its CI selection check (`tests/CLAUDE.md`, "CI selection check") |
| The public API | `PublicApiChangeTests` (`tests/CLAUDE.md`, "Unit tests") |
| `Configuration.xsd` | Regenerate `Configuration.cs` as `src/CLAUDE.md` describes ("Regenerating `Configuration.cs` after editing the XSD") |
| Profiler C++ | `build.ps1` and the profiler unit tests (`build-dotnet-agent`) |
| Linux-only behavior | The matching container test (`run-integration-tests`) |
| CI workflows, docs, or skills only | No agent run; validate the files you changed (for example `jq` for JSON) |

## Report

Show the commands you ran and the pass and fail counts. For a bug fix, also show a test that fails before the fix and passes after it.
