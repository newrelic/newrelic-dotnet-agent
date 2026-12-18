# Review guidelines

A starting point. Add or change a rule by PR, and show the failure or cost behind it in the PR.

The agent runs inside the customer's process, so a defect here costs more than it does in most code.

## Always Important
- A crash or hang of the host app.
- Sensitive data in logs, or sent to New Relic.
- Data sent to New Relic that is wrong or missing.
- Measurable CPU or memory overhead.

## Priorities, in order
1. Correctness.
2. Consistency with existing patterns in this repo.
3. The simplest change that meets the goal.
4. CPU and memory cost. The agent shares the customer's process.

## Check against CLAUDE.md
Check changed lines against each CLAUDE.md file in the folder of a changed file or above it. A broken written rule is a finding, not a Nit.

## Checks
- Scope: each mechanism has a scenario that needs it: a supported input, an error path the agent must survive, or a failure the goal names. Other code gets cut, and extras go to a follow-up PR. Extra paths ship untested into customer processes.
- Parity: the PR lists every behavior change for existing inputs, and no test locks in a regression. A silent change reaches every customer who upgrades.
- Comments and PR text are true. Order-dependent logic says that order matters.
- A performance claim has a measurement. Reasoning alone is not a measurement.
- A bug fix shows before/after proof: a test that fails without the fix.

## Report format
- Mark a finding you did not verify as "not verified".
- Naming is a Nit only. At most five Nits.
- A re-review covers only what changed since the last review. One round by default: review the whole change again only when it adds new logic.

## Skip
Generated `Configuration.cs`, lockfiles (`packages.lock.json`), and anything the build or CI enforces.
