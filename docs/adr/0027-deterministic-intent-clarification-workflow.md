---
type: reference
title: "ADR-0027: Deterministic Intent, Clarification, and Plan Validation Workflow"
description: "Wraps external agent planning with deterministic grounding, ambiguity checks, structured clarification, and plan validation."
---
# ADR-0027: Deterministic Intent, Clarification, and Plan Validation Workflow

## Status

Accepted (2026-05). The grounding surface and the material-ambiguity rule
set landed in honua-server #742 (see the Implementation Landing section
below). `GroundingRequest`, `GroundingResult`, `ClarificationModels`,
`IntentDrafter`, and `GroundingService` (renamed from `SpecGroundingService`)
are live on `origin/trunk`.

> **Amendment (2026-12-21):** Verified against `origin/trunk` (`src/Honua.Ai/Features/Grounding/`, `src/Honua.Ai/Features/Protocols/Mcp/Mcp/Grounding/`). Clarifications vs the original text below:
> - Honua Server makes **no model calls**; references to a "probabilistic planner" or "the model may..." apply only to external client agents calling the server's deterministic MCP/API surface.
> - Former map/app envelope outputs and "builder workflows" were retired by [ADR-0081](0081-supersede-studio-skills-primary-agent-sdk.md).
> - The previously linked `docs/developer/GROUNDING.md` no longer exists on `origin/trunk`; link removed.

## Context

LLMs are useful for interpreting goals, ranking options, and proposing analysis
plans, but they are not reliable enough to execute geospatial workflows safely
without a deterministic control structure.

Specific risks include:

- silent guessing when requests are underspecified
- invalid or non-executable tool sequences
- unsupported or unauthorized capability use
- inconsistent result packaging
- hidden assumptions and poor provenance

Honua already has a precedent in the NL query pipeline:

- a constrained `FilterPlan`
- a compiler that validates properties and operators
- deterministic translation into a canonical AST

That pattern should be generalized for analyst and builder workflows.

## Decision

Honua will standardize on a deterministic workflow around a probabilistic
planner.

### Workflow Shape

The workflow will be:

1. capture partial intent
2. ground against available data, processes, templates, and policies
3. decide whether clarification is required
4. gather clarification via structured elicitation when required
5. compile a canonical plan
6. validate the plan deterministically
7. execute through deterministic services
8. package outputs with map, provenance, and optional app artifacts

### Clarification Policy

Clarification is required when:

- a required input is missing
- multiple materially different interpretations remain plausible
- a destructive or publish action is requested
- a policy or permission boundary is crossed
- grounding confidence falls below the configured threshold

Clarification is not required when:

- defaults are explicitly allowed by policy
- the assumption is low-risk and can be recorded transparently
- the workflow is in draft or dry-run mode

### Deterministic Boundaries

The model may:

- interpret user language
- rank candidate datasets
- rank candidate processes
- propose map/app refinements

The deterministic system must own:

- schema validation
- capability checks
- authorization
- state transitions
- artifact persistence
- result package shape
- provenance capture

### Result Packaging

Every executed workflow must emit explicit stage results and a final result
package with:

- status
- assumptions
- provenance
- artifacts
- `Map` envelope (retired by ADR-0081)
- `App` envelope when produced (retired by ADR-0081)

## Consequences

### Positive

- Honua gets a repeatable, auditable workflow instead of prompt-only behavior.
- Clarification becomes policy-driven instead of ad hoc.
- MCP and gRPC can share the same canonical plan and result objects.
- Evaluation becomes measurable at each stage, not only at final output.

### Negative

- More contract design work is required up front.
- The planner/executor split introduces more interfaces and result types.
- Some apparently simple tasks will require extra clarification turns by design.

### Follow-On Work

- Define the canonical `AnalysisIntent`, `AnalysisPlan`, and stage result types.
- Define MCP elicitation flows for clarification.
- Define plan validation and result packaging contracts in gRPC.
- Build an evaluation suite that scores clarification quality, plan validity, and
  final output quality separately.

### Implementation Landing

- Honua-server #742 lands the deterministic grounding surface and the
  material-ambiguity rule set this ADR defers. Thresholds are bound from the
  `Operator:Grounding` configuration section so the eval suite can re-tune
  without a contract change. (The former `docs/developer/GROUNDING.md` doc
  referenced at landing is no longer present on `origin/trunk`.)
