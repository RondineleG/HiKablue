# Goal prompt — take HiKablue through production readiness

Copy the text below into a new Goal at the repository root.

```text
Implement and validate the HiKablue production readiness plan in pre-prd.md end to end. Start from the current checkout. Deliver working changes, regression tests, operating instructions and traceable evidence. Finish with a release decision supported by the evidence. This goal authorizes local implementation and isolated testing. It does not authorize public deployment.

Read AGENTS.md, .agc/AGENTS.md, .agc/RULES.md, .agc/PLAYBOOK.md, vpn-debian-specification.md and pre-prd.md. Inspect HEAD, branch, uncommitted work, pinned tools, CI and existing controls. Preserve other contributors' changes. Resolve discrepancies using the actual code and approved architecture. Surface design conflicts before changing privileges, routing, protocol or milestone order. Keep WireGuard as the production transport and the Rust UDP engine confined to the isolated lab. Preserve protobuf numbering, ACK semantics and existing client compatibility.

Use pre-prd.md as the persistent task list. On each resume, read its evidence log and git history. Identify the earliest unblocked item, its dependencies, the responsible owner and the observable pass condition. Show a short plan, then implement it immediately. Reuse passing controls. Add a failing regression test for each reproducible gap, make the smallest coherent change, rerun the test and exercise failure, recovery and rollback paths. Continue across items without waiting for routine confirmation.

Begin with the baseline and M10. Instrument M14 early. Run M11 lab profiles before authorized target-network checks. Establish approved budgets before M12 load tests. Exercise M13 in disposable environments. Prepare M15 review and release verification on the frozen candidate. Complete applicable commercial and privacy controls before enrolling users. Conduct M16 only with explicit beta approval. Use beta evidence for monthly availability. Prepare the M17 decision and stop before live rollout unless separate approval covers that exact candidate and environment.

Run the commands in pre-prd.md and relevant CI gates. Keep at least 90% line coverage for each component. Distinguish compile, forwarding, HTTP, recovery, lab and target-network results. Never substitute the rootless engine scenario for WireGuard tests. Never infer a full soak, monthly availability, independent audit or operator approval from a shorter test or a simulation.

Use synthetic accounts and traffic only in approved isolated labs. Keep secrets, raw logs, packet contents and identifiable data out of Git. Do not alter unrelated host routes or firewall state. Arrange cleanup before each exercise. If a dependency is missing, try a local installation or compatible isolated runner without weakening the assertions. Stop the affected activity on unexpected leakage or unrelated state changes and restore the baseline.

For external authorization, credentials, paid resources, third-party review or destructive actions, record BLOCKED with the precise missing input and responsible role. Ask only for the necessary decision. Continue all independent work. Do not contact third parties, publish, push, merge, sign, tag, enroll users or deploy without explicit authorization.

For each item, append the tested SHA, UTC date, environment, exact command, expected and observed result, evidence reference and next action. Keep failed attempts. Check an item only when its own criteria are met. Update the English, Spanish and Brazilian Portuguese books in the same implementation milestone, with matching chapter IDs, code references, exercises, glossary and revision notes. Run book parity, shell checks and git diff --check. Use scoped feat/ or fix/ branches and lowercase English Conventional Commits. Keep implementation commits separate from subsequent evidence that refers to their SHA.

Before finishing, reconcile every checklist ID. Rerun impacted checks on the final candidate. Return completed and open IDs, commits, changed files, test counts, coverage by component, observed network and recovery metrics, outstanding risks, rollback instructions, required approvals and the next concrete action for each blocker. Report HOLD whenever required evidence is missing. Do not report production readiness solely because local tests passed.
```
