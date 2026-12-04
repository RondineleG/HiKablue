# HiKablue Agent Coding Guide

This directory contains the small, project-specific workflow for coding agents. It adapts the role routing, explicit rules, and review/implementation playbooks of the OverGeared `.agc` template; it is not a copy of that .NET template or an autonomous multi-agent runner.

## Start here

1. Read the repository-root `AGENTS.md` and `vpn-debian-specification.md`.
2. Read `.agc/RULES.md` for non-negotiable project rules.
3. Use `.agc/AGENTS.md` to select the workflow for the current role.
4. Read `.agc/IMPLEMENTATION.md` only when the user explicitly asks for the initial TUN implementation task.

The architecture specification is the source of truth for protocol and topology. This directory governs the engineering workflow and safety checks; it does not redefine the architecture.

## Structure

| File | Purpose |
|---|---|
| [`AGENTS.md`](AGENTS.md) | Role-based entry point and document routing. |
| [`RULES.md`](RULES.md) | Mandatory safety, verification, documentation, and change rules. |
| [`PLAYBOOK.md`](PLAYBOOK.md) | Review → specify → plan → implement → verify → update workflow. |
| [`IMPLEMENTATION.md`](IMPLEMENTATION.md) | Scope and acceptance checklist for the initial TUN implementation task. |
| [`CODE_REVIEW.md`](CODE_REVIEW.md) | Focused review checklist for network, lifecycle, tests, and ebook parity. |
| [`adr/README.md`](adr/README.md) | When and how to record a durable architecture decision. |

Reusable skills live in [`docs/skills/`](../docs/skills/README.md), separate from mandatory rules. They are reference instructions, not executable commands and not guaranteed to auto-load in every agent runtime.

## Tracking and commands

Use the repository's chosen issue, pull-request, or session tracker as the single source of task status. Do not add a second JSON task tracker unless the project explicitly adopts it.

The Rust engine and client live in `engine-rust/`, the Go agent in
`agent-go/`, and the C# control plane in `control-dotnet/`. The gRPC
contract lives in `proto/`. Each component README lists its build and test
commands. `tests/checks.sh` runs the local gate and `--lab` adds the
isolated integration scenarios.
