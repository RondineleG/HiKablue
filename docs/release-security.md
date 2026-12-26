# Signed Debian release candidates

The release workflow builds a versioned Linux x86-64 archive from the
selected commit, checks the application quality gate and dependency/secret
scan, tests the packaged installation layout, and generates a CycloneDX
dependency inventory. The Rust lockfile, Go module files, and NuGet lockfiles
pin resolved dependencies. The workflow pins its actions and scanner. The
runner image remains a GitHub-managed Ubuntu image.

Pull requests build and test an unsigned candidate with read-only
permissions. After review and merge, an authorized maintainer can dispatch
the workflow on `main` with the approved version. The signing job uses
GitHub's short-lived OpenID Connect identity and Sigstore artifact
attestations. It signs provenance for the archive, inventory and checksum
file, and a separate CycloneDX attestation binds the inventory to the
archive. It verifies the recorded provenance and uploads the verified
candidate to GitHub Actions. Publication and tagging are separate
maintainer actions. The workflow does not create a release or tag.

## Verify before installation

Acquire the expected source commit from the reviewed GitHub revision or
the maintainer's independently verified release metadata. Put the downloaded
archive, CycloneDX JSON, `SHA256SUMS`, and both JSONL bundles in a fresh
directory. Run the verifier from the reviewed repository checkout using
a recent GitHub CLI with `gh attestation verify` support.

```bash
bash deploy/debian/verify-release.sh "$CANDIDATE_DIR" "$VERSION" "$SOURCE_SHA"
```

The verifier requires the exact repository, signing workflow, main source
ref, and source commit, and rejects self-hosted runner provenance. It
verifies both attestation types and each expected checksum before making
the package available for extraction. Reject the candidate if any step
fails. Only after verification, extract it into a fresh directory and
pass the extracted version to the [Debian installer](../deploy/debian/README.md).
Use the same verification for any rollback package. The existing Debian
systemd upgrade exercise should be run against the approved candidate
before publication.

The signed inventory covers the source dependency graph, including test
dependencies. The package gate compares dependency names and versions from
Cargo.lock, go.mod, both NuGet lockfiles and the dashboard fixture's npm
lockfile with the CycloneDX package URLs. The npm development dependencies
are included because they participate in dashboard verification.
A missing direct or transitive coordinate blocks packaging. The inventory
does not enumerate every host OS library or prove exact
runtime reachability. Retain the bundles with the archive and record
the trusted revision and verification result in the maintenance record.

## Rehearse an upgrade with two verified packages

[Issue #42](https://github.com/RondineleG/HiKablue/issues/42) requires a
rollback to a known package. The unsigned packaging smoke test changes a
copy's version. It cannot establish which bytes a real rollback restores.
Use two distinct approved versions and obtain each full source SHA from
its own reviewed revision. Keep each five-file download in a separate,
private directory. Use Bash on Linux with GNU tar, coreutils, diffutils
and the GitHub CLI described above. Run as an ordinary user.

```bash
bash tests/release-security/verified-upgrade.sh \
  "$BASELINE_DIR" "$BASELINE_VERSION" "$BASELINE_SHA" \
  "$CANDIDATE_DIR" "$VERSION" "$SOURCE_SHA"
```

Both packages must pass the existing verifier before either is extracted.
The test must reject a mismatched embedded version or source commit. It
installs the baseline and candidate into a temporary root, checks the
active files, systemd units and preserved configuration, then rolls back
and checks the baseline again. Record both versions, SHAs, archive digests
and the exit status. Stop on failure. Reacquire missing inputs from the
approved run and confirm each expected revision independently.

This rehearsal neither starts services nor signs a release. The
[fixture test](../tests/release-security/verify-release.test.sh) uses
temporary signatures and a local substitute for the GitHub CLI. The
Debian 13 systemd exercise below still requires the approved packages
and an isolated guest. See [Chapter 5](../book/en/ch05-deployment-recovery.md#signed-release-evidence).

## Rotate and revoke trust

This model has no repository-held release private key. GitHub and Sigstore
issue an ephemeral signing identity for the trusted hosted workflow.
Update the verifier only after reviewing any change to the repository or
workflow identity and the GitHub/Sigstore trust roots. If the workflow or
account is compromised, suspend publication, revoke affected account
access, record rejected artifact digests and workflow runs in the release
incident record, and re-attest a reviewed clean build. An already-issued
transparency entry remains evidence of its original signing event.
Authenticity checks cannot substitute for a maintained list of withdrawn
candidates.

## Dry run

Install the pinned Trivy scanner as described in the CI runbook. On a
clean tree with the project's pinned toolchains and Trivy on PATH, run:

```bash
bash tests/release-security/verify-release.test.sh
bash deploy/debian/package-release.sh 0.0.0-ci "$CANDIDATE_DIR"
bash tests/release-security/install-candidate.sh "$CANDIDATE_DIR" 0.0.0-ci
```

Use a new output directory. The test verifier uses ephemeral fixture
signatures for policy and tamper cases. The package exercise uses an
isolated root with systemd disabled. The trusted OIDC signing path is
exercised by a dispatch on main after the workflow is approved and merged.

## MVP candidate lab results

[PR #53](https://github.com/RondineleG/HiKablue/pull/53) combines the
following isolated exercises. Timing values describe individual runs.
The network samples used synthetic services inside Linux namespaces.

| Revision and exercise | Observed result |
| --- | --- |
| [5e8f2f3 · streaming promotion](https://github.com/RondineleG/HiKablue/actions/runs/49553684372) | From the stop request, a write committed at 351 ms and application checks passed at 3,570 ms. The caught-up standby retained the active lease and audited revocation. |
| [50aa415 · monitoring](https://github.com/RondineleG/HiKablue/actions/runs/49554148092) | Nine dashboard panels, live queries through Grafana and three alerts firing and clearing passed. |
| [58d47df · WireGuard](https://github.com/RondineleG/HiKablue/actions/runs/49555142753) | Both clients completed all 30 HTTP samples in each profile. Split p95 was 4.07/3.60 ms for A/B and full scenario p95 was 2.30/2.21 ms. Roaming recovered in 38 ms. Both TCP directions reached 33.5 Mbit/s. Signed token renewal passed separately. |
| 64f8ef7 · offline Debian 13 VM | The unsigned Linux x86-64 build passed upgrade from 53ddd9273238 and rollback to that baseline with systemd. Registration, admin access, tunneled HTTP and revocation passed at each stage. The legacy probe returned 401, 404 and 401 as the route was disabled and restored. |

For the VM exercise, use the [systemd test](../tests/deploy/systemd-upgrade.test.sh)
in a disposable guest with the two extracted release directories.

```bash
bash tests/deploy/systemd-upgrade.test.sh "$BASELINE" "$CANDIDATE"
```

The lab archive for `1.0.0-rc.1` had SHA-256
`3291c8900beb6de590c16450adecbcbf67daa3f5ed651eb16f23ddb88e054453`.
This identifies the unsigned experiment only. Retain heartbeat compatibility
until the [migration criteria](heartbeat-migration.md) are met. Deployment
network acceptance requires a separately approved scope.

Before releasing, confirm the [required security check](ci-runbook.md#required-check-for-release-candidates)
and independent maintainer approval. After merge, dispatch **Debian release
candidate** on main with version `1.0.0-rc.1`. Verify the attestations against
the reviewed main commit, record the new digests and repeat the VM test
with verified releases before tagging or publication.
