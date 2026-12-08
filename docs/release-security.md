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
