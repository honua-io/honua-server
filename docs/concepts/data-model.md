---
type: concept
title: "Data model"
description: "Connections reach Datasets; Layers expose them through Services, organized in Folders within an Environment."
---

# Data model

The [Honua vocabulary](domain/README.md) defines one set of names for the Console, Studio, SDKs, APIs, database schema, and model. An **Environment** is one Honua server managed by a Console. Within it, **Connections** reach **Datasets**, **Layers** expose those Datasets through **Services**, and **Folders** group Services. **Maps** and **Apps** reference served Layers and have their own saved-content lifecycle.

```text
Environment
  Connection → Dataset → Layer → Service → enabled protocol endpoints
                                      ↑
                                    Folder (or root)

Studio Map/App → drawing layers → served Layers
  Draft → Version → Released
```

These are views of the same relationships. A Folder move organizes a Service; publishing a Layer exposes data; saving a Map records content; going live activates a saved Version.

## Connections and Datasets

A [Connection](domain/connection.md) registers a database or file that Honua can reach. Registration makes candidate tables discoverable; it does not publish every table or grant access to viewers. Credentials are encrypted or supplied through supported secret references and are never returned as Catalog metadata.

A [Dataset](domain/dataset.md) is the collection of records, features, or imagery. Its identity is independent of protocol and physical location. An imported file and an existing database table can contain equivalent information while having different update rules. Provider support and storage mode determine what Honua can do with them; see the [data source reference](../reference/configuration/data-sources/README.md).

## Layers and Services

A [Layer](domain/layer.md) exposes a Dataset in a [Service](domain/service.md). It brings together schema, geometry and CRS, physical access, capabilities, policy, and display defaults. One Dataset can be exposed through several Services without inherently copying its data.

Source-backed Layers keep the source table authoritative and do not accept feature writes through that binding. Managed publishing copies source rows into Honua's managed store, which becomes authoritative for the Layer and no longer tracks the source table. Editing also requires the relevant declared capability and permissions. See the [storage-mode and edit-capability contract](../reference/admin-api/connections-and-layers.md#editable-layers).

For smooth cross-protocol publishing, use an integer primary key where FeatureServer requires it, one geometry column with an explicit type and SRID, a spatial index, and simple field names. FeatureServer reserves `objectid` and `shape` for the primary-key and geometry roles. AI workflows do not edit source feature data.

A Service is a named group of Layers with one explicit list of enabled protocols. It also carries settings such as record limits and an access policy. A permissive Service cannot override a restrictive Layer policy: deny wins. A Service's existence does not enable every protocol or every write capability.

Keep returned identifiers distinct. A Dataset's logical identifier, its numeric storage-layer handle, and a Layer's identifier within a Service have different scopes. OGC collection IDs and GeoServices Layer indexes are protocol identifiers; use discovery values instead of deriving one from another.

## Folders and Environments

A [Folder](domain/folder.md) groups Services within an [Environment](domain/environment.md). The hierarchy is **Folder → Service → Layer**, with Services also allowed at the root. A Service belongs to one Folder, and Folders do not nest. Moving a Service preserves its identity and does not move or copy the underlying data.

Folder membership does not grant permissions. Public path reservations protect the original Service identity across moves and renames. Environment selection chooses the server where an action runs; a database Connection chooses data reachable by that server.

## Styles, Maps, and Apps

A [Style](domain/style.md) describes drawing and label rules. Shared Layer styles feed supported protocol rendering and discovery surfaces. A Map can override drawing choices without modifying the shared Layer's defaults. Descriptive metadata such as title, attribution, provenance, and keywords also feeds discovery from shared definitions.

A [Map](domain/map.md) combines ordered drawing layers, data references, styles, labels, and view state. An [App](domain/app.md) adds controls, widgets, and interactions. A drawing layer is Map-local rendering configuration; several drawing layers can reference one served Layer.

Studio content starts as a mutable [Draft](domain/content-version.md). Saving creates an immutable Version. **Released** means a saved Version is active at its governed route; **Go live** means activate that Version. Previewing or saving does not activate a route or grant access to dependent data. The [current activation and Approval contract](domain/publication.md) and [ADR-0081](../adr/0081-supersede-studio-skills-primary-agent-sdk.md) determine what the deployed system permits and what has been qualified.

## Catalog, authority, and background work

The [Catalog](domain/catalog.md) is the browsable listing of Services, Layers, and Apps. Listing an object or receiving its URL does not grant access. [Users and Roles](domain/permissions.md), object policies, and scoped [API keys](domain/api-key.md) determine effective authority.

A [Proposal](domain/approval.md) records a requested change; Approval is the authorized decision on it. An [Operation](domain/task.md) is a typed control-plane action. A [Job](domain/job.md) records one accepted background execution, such as import, export, or process, with status, progress, and results. Acceptance is not completion. Consult each API contract for its current routes and payloads.

## The same graph inside the system

A Dataset owns logical identity and data semantics. An internal [storage binding](domain/storage-binding.md) connects it to a Connection and locator. A Layer links that Dataset to a Service, optionally selects a binding, and carries its Service-local identifier. Folder membership organizes the Service. Maps and Apps reference Layers and retain their own Drafts, Versions, and Released state.

An internal [principal](domain/identity.md) identifies the User or automation for authorization and audit. Credentials authenticate that principal. Storage binding and principal are the only internal-only concepts in the vocabulary; the model uses Dataset, Layer, Map, and App just as users do.

The current implementation still uses legacy resource, publication, and content-item names in some types, stored metadata, and APIs. A forward migration will convert existing databases after a verified backup and draining pending Proposals; steady-state readers will use only canonical shapes. These legacy names do not define additional concepts. Studio's Content library retains each kind's explicit discriminator and name, including Map, App, Dashboard, Report, Form, Process, Query, Workflow, GP, and ETL. Use current API references for exact fields and routes until the changes land. Protocol adapters preserve required protocol wire names. Declarative metadata export, diff, Approval, and apply operate on this same graph.

## Where to go next

- [Honua vocabulary](domain/README.md) — canonical definitions
- [Quickstart](../get-started/quickstart.md) — publish your first Layer
- [Publish Layers](../guides/publish/publish-layers.md) — registration, publishing, and verification
- [Protocols](protocols.md) — supported exposure surfaces
- [Admin API overview](../reference/admin-api/overview.md) — control-plane contracts
