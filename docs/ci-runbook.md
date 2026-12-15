# CI runbook

## GitHub Actions incident

On 2026-12-07 the GitHub API showed that the latest PR quality job and the
latest Rust job on `main` both failed before receiving a runner. Their check
annotations recorded an account lock due to billing. Both job responses
had an empty runner name and no steps. [PR quality run](https://github.com/RondineleG/HiKablue/actions/runs/47478055404/job/145542127502)
· [main Rust run](https://github.com/RondineleG/HiKablue/actions/runs/47478144972/job/145542398328)
· [issue #33 and billing deferral](https://github.com/RondineleG/HiKablue/issues/33#issuecomment-7493068297)

GitHub allocated runners to [PR #43](https://github.com/RondineleG/HiKablue/pull/43)
on 2026-12-07. The first Rust suite reached unit tests and failed because
the runner's effective UID matched a UID the test assumed was unrelated.
The fixture now chooses agent and unrelated UIDs distinct from the
process owner. [Rust failure](https://github.com/RondineleG/HiKablue/actions/runs/47916554790/job/146967921559)

Read the job and its annotations to distinguish setup failures from
commands that actually ran. These requests are read-only.

```bash
gh run view 47478055404 --repo RondineleG/HiKablue --json jobs,url
gh api repos/RondineleG/HiKablue/check-runs/145542127502/annotations --jq '.[].message'
gh run view 47478144972 --repo RondineleG/HiKablue --json jobs,url
gh api repos/RondineleG/HiKablue/check-runs/145542398328/annotations --jq '.[].message'
```

## Validate a change locally

Use Linux, Bash, Git history with `origin/main`, Python 3, ShellCheck, and
Docker for PostgreSQL Testcontainers. Go comes from `agent-go/.go-version`,
Rust and its LLVM coverage tools come from `rust-toolchain.toml`, and
`global.json` selects the compatible .NET 10 SDK. Start on a compliant
`fix/<slug>` or `feat/<slug>` branch, then run from the repository root.

```bash
bash tests/checks.sh
bash tests/validate-commits.sh
bash tests/lab/check-diff-safety.test.sh
bash tests/coverage.test.sh
bash tests/check-shell.sh
bash tests/book/check-parity.sh
```

The focused fixtures exercise invalid branch names and commit subjects,
unreadable diff references, forbidden changes, and below-threshold or
missing coverage. The full gate measures Rust lines, Go statements, and
C# lines separately with a minimum of 90% each. A partial pass indicates
the privileged stages were skipped. In an approved isolated Linux lab with
synthetic traffic and the documented tools, run `bash tests/checks.sh --lab`.
Record builds, bidirectional ping, application connectivity, and cleanup
from the respective steps. [Lab prerequisites](../tests/lab/session-e2e.md#prerequisites)

## Require hosted checks on main

After billing is restored, publish the scoped PR for review and confirm the
GitHub Actions jobs on the proposed merge commit. The source branch name
and commit subjects are checked against the PR event. The safety scanner
uses the PR's merge base or the previous commit of the push. Require a PR
and the following GitHub Actions job names in the `main` ruleset or branch
protection, with the branch up to date and without bypasses where supported.

| Required job name | Workflow and evidence |
| --- | --- |
| `Validate commits` | [validate-commits.yml](../.github/workflows/validate-commits.yml) · PR source-branch and commit-subject fixtures and validation |
| `no forbidden network/secret changes outside lab-owned files` | [lab-safety.yml](../.github/workflows/lab-safety.yml) · diff tripwire and negative fixtures |
| `sh -n + shellcheck` | [shell-lint.yml](../.github/workflows/shell-lint.yml) · shared [script](../tests/check-shell.sh) for syntax and lint |
| `fmt, clippy, test, release build` | [rust-ci.yml](../.github/workflows/rust-ci.yml) · locked Rust checks |
| `Go, .NET and coverage gate` | [quality.yml](../.github/workflows/quality.yml) · Go formatting and vet, .NET build, and [coverage](../tests/coverage.sh) with [fixtures](../tests/coverage.test.sh) |
| `en / es / pt-BR editions in sync` | [book-parity.yml](../.github/workflows/book-parity.yml) · parity of [English](../book/en/ch03-control-plane.md), [Spanish](../book/es/ch03-control-plane.md), and [Brazilian Portuguese](../book/pt-BR/ch03-control-plane.md) editions |

These workflows run on every PR targeting `main`. GitHub can leave a
path-filtered required check pending indefinitely. The separate
[TUN/UDP ping workflow](../.github/workflows/netns-ping.yml) runs when
its inputs change. Keep it outside the unconditional required set.
[GitHub required status checks](https://docs.github.com/en/pull-requests/how-tos/merge-and-close-pull-requests/troubleshooting-required-status-checks)

Confirm that a failing required PR check blocks merging. Once the approved
PR is merged, record the successful PR and `main` run links and SHAs.
Commit validation applies only to the PR. Local validation and historical
runs cannot supply hosted evidence for a new SHA.

## Test the operations dashboard

On a workstation with Node.js and Chromium, use the pinned fixture
dependency and run the browser suite from the repository root.

```bash
npm ci --prefix tests/dashboard
npm test --prefix tests/dashboard
```

Set `CHROMIUM_PATH` if Chromium is installed outside `/usr/bin/chromium`.
The browser uses test-only routes for the issuer and the API. The .NET
HTTP tests verify deployment settings, CSP and the bearer capabilities
endpoint against the application.

## Dependency and secret scanning

The [security workflow](../.github/workflows/security.yml) scans the checked-out
commit on pull requests, main pushes, and a weekly schedule. It can also
be called by a release workflow. Treat the `Dependency and secret scan`
job as a required check for `main` and a release gate alongside the quality
checks. The checked-out workflow and policy are part of the proposed change.
Review changes to the workflow, scanner scripts, and exception file before
merging. Require independent maintainer approval for changes to that policy
and keep this requirement enforced in the applicable branch rules. Advisory database
download, scanner, or inventory errors block the gate.

On Linux x86-64, from the repository root, install the checksum-verified
scanner and run the check against the current commit.

```bash
scanner_dir=$(mktemp -d)
bash tests/security/install-trivy.sh "$scanner_dir"
PATH="$scanner_dir:$PATH" bash tests/security/scan.sh
python3 -B -m unittest discover -s tests/security -p '*_test.py'
rm -rf -- "$scanner_dir"
```

Trivy must report five inventories. These come from Cargo.lock, go.mod,
both NuGet lockfiles and `tests/dashboard/package-lock.json`. The dashboard
tests use Playwright as a development dependency. Keep `--include-dev-deps`
enabled so that Trivy includes it. If the npm inventory is missing, check
the lockfile and scanner options before investigating advisory results.
Review each reported advisory by ID, affected version, path, and fix version.
High, Critical, and Unknown findings block the gate. Low and Medium findings
are visible for triage. Upgrade the dependency and regenerate its lockfile.
After an intentional NuGet dependency change, run
`dotnet restore control-dotnet/VpnControl.Tests/VpnControl.Tests.csproj --force-evaluate`
locally and review both lockfile diffs. CI restores in locked mode.

A maintainer may approve a temporary advisory exception after recording its
impact and remediation plan. Use an exact manifest `target`, advisory `id`,
`package`, installed `version`, accountable GitHub `owner` (a user or
team mention), specific `reason`, repository `issue` (for example `#38`),
and UTC `approved` and `expires` dates in `tests/security/exceptions.json`.
The policy rejects duplicate and expired entries and caps each reviewed
period at 30 days from approval. Renewal requires a new independent
maintainer review recorded in the tracking issue before changing either date.
Remove the entry when the fix lands. Secret findings always fail the gate. Rotate
any exposed credential, investigate the source privately, and follow the
repository's incident process. The secret report is temporary and can contain
credential material, so it is neither printed nor uploaded.

This scan covers the tracked snapshot. It does not inspect deleted commits,
runtime credentials, host libraries, or whether vulnerable code is reachable.
A successful run is limited to supported package formats and the downloaded
advisory database. If the database is unavailable, verify registry access and
rerun the job. Keep the release gated while the failure is investigated.

### Advisory remediation example

[Run 49536839252](https://github.com/RondineleG/HiKablue/actions/runs/49536839252)
blocked CVE-2026-97044 and CVE-2026-97047 in Go and CVE-2026-128145 in
both NuGet graphs. The repair selects golang.org/x/net v0.64.0 and
Microsoft.Bcl.Cryptography 10.0.16. Review both lockfile diffs, restore
with locked mode and require a fresh scan. No exception is needed.

### Required check for release candidates

An administrator can import [the branch ruleset](main-security.ruleset.json)
under Settings → Rules → Rulesets. If a rule already exists, inspect the
effective settings before making changes. Preserve all other restrictions.
Require the exact check name from GitHub Actions on the main branch.

Run `python3 tests/security/main_rule.py` from the repository root with
an authenticated GitHub CLI. It reads the effective rules for main.
The release workflow repeats this check before signing. An inaccessible
API, malformed response or missing check stops signing. A green scan on
one commit alone cannot establish enforcement. The check does not certify
review independence or the absence of ruleset bypass permissions.

Have an independent maintainer inspect the pinned scanner, snapshot script,
advisory policy, exception list and workflow permissions. Record approval
on the reviewed PR revision. Retain the Actions run links and recheck
after policy changes.
