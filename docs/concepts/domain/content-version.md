---
type: concept
title: "Draft, Version, and Released"
description: "Mutable authoring state and an immutable saved snapshot with stable identity."
tags: [gis, domain-language]
aliases: ["save","revision","version","restore","reopen","undo"]
sources:
  - id: contract
    resource: "/adr/0081-supersede-studio-skills-primary-agent-sdk.md"
relations:
  - predicate: relates_to
    target: "/concepts/domain/publication.md"
  - predicate: relates_to
    target: "/guides/workflows/save-resume-map.md"
  - predicate: relates_to
    target: "/concepts/domain/identity.md"
---

# Draft, Version, and Released
A draft is mutable authoring state. Its generation supports optimistic concurrency. Saving creates an immutable version; reopening a version creates a new draft rather than modifying that historical snapshot.[^contract]

A Version is **Released** when it is active at its governed route. **Go live** means activate that saved Version, subject to the current [activation and Approval contract](publication.md). Saving a Version or previewing a Draft does not release it or grant access to its dependent Layers.

“Restore the earlier map” can mean reopen a previous version for editing or activate an earlier saved Version. Identify the intended effect before changing [activation](publication.md). A browser undo operation is not automatically a durable revision restore.

Record Map or App, Version, and content-hash identities where returned. On a generation conflict, read the current draft and reconcile; do not overwrite changes simply by retrying with a newer number.

Use [save and resume](../../guides/workflows/save-resume-map.md). Validate the saved composition and reopen it under the intended [identity](identity.md), with its referenced layers still readable.

[^contract]: [Source contract](../../adr/0081-supersede-studio-skills-primary-agent-sdk.md).
