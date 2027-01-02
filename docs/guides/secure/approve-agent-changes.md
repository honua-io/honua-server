---
type: guide
title: "How to approve an agent-proposed change"
description: "Review an exact proposal in a human Console session and follow it to completion."
---
# How to approve an agent-proposed change

The rc.2 approval model requires **one human decision** for an agent-initiated
change in every edition. The requesting person may make that decision; a
second person is not required unless the operator sets
`Operations__Approval__AllowSelfApproval=false`. The agent cannot approve on your
behalf, and typing “yes” in a conversation is not a recorded server approval.

With that setting at `false`, a change requested with an agent key counts as requested
by the people who received the key: whoever created it and whoever rotated it. None
of them can approve the change, even after their account is deleted; another
approver must. With the setting at its default, `true`, they can approve it.

**Version note:** human-session enforcement and requester approval are live in
rc.2. Upgrade the server and Console together; older deployments can still
reject approval by the requester or accept credential types that rc.2 rejects.

## What an agent must have approved

An agent is any caller on the MCP endpoint, or a request made with an API key
that carries the `agent` grant. A standard key, password or token that was used on
`/mcp` also counts, as described below. When an agent changes a service access policy
or a published layer's metadata (access, editing, attribution, licence or time
settings), or publishes (a layer, a service or Studio content), the server files a
proposal instead of making the change, and the agent receives `RequiresApproval` with the proposal
reference. Holding an administrator key does not exempt an agent, and operator
policy rules cannot remove this requirement. A direct admin API call from an
agent for any of these changes is refused with an approval-required error that says
how to submit it for approval. Enabling or disabling a layer over direct admin
REST is also refused for an agent; use `honua_admin_layer_set_enabled` or
`POST /api/v1/operations/admin.layer.set-enabled/submit` to file a proposal for
one human approval in Console. Some changes are refused for agents outright:
refreshing a layer, role permissions,
OAuth scopes and OAuth client registration, scene generation, ingestion, registration and access settings, form package publication,
Console content publications and their sharing, row and field policies, and the
owner of Console content. Make those changes yourself in Console.

Give each agent its own agent key (`"kind": "agent"`, which always carries the
`agent` grant) and only the grants its task needs. Do not give an agent the
bootstrap admin password, your own sign-in token or a standard key: the server
cannot tell an agent that uses them only over the REST API from you, so none of
these rules apply. Once one of them is used on `/mcp`, the server treats your own
REST requests with it as an agent's too, for at least an hour: direct admin
changes and feature edits are refused, and changes sent as operations can be held
as proposals. Use a separate key for your own scripts; see
[a key used on `/mcp` counts as an agent everywhere](../connect/ai-agents-mcp.md#a-key-used-on-mcp-counts-as-an-agent-everywhere).
An API key created from a proposal an agent made is an agent key even
after you approve it. An agent key cannot manage API keys or client-certificate credentials, or exchange its credentials
for a portal token. Studio rollback requests also require approval because they
can change the published version. Under the default policy an agent edits and saves
versions of its own unpublished Studio drafts without a proposal per edit; deleting a
draft, reopening a saved version or working on another principal's draft still needs
approval, and publishing the result always does. See
[AI agents over MCP](../connect/ai-agents-mcp.md#agent-changes-need-one-human-approval).

## Review and approve in Console

You need an interactive sign-in to the correct Console environment and the
approval grant for the proposed action. Read or edit access alone does not
grant approval authority.

1. Keep the operation and proposal references returned by the agent. A
   submitted or awaiting-approval result means the change has not completed.
2. Sign in to Console as yourself and open **Approvals** (`/console/inbox`), or follow
   the proposal's **Open approval** link when one is supplied.
3. Select that proposal. Review its target environment, resource, requested
   change, warnings, and exact saved version or revision. Check that it is the
   action you intended, rather than a newer edit or another user's request.
4. Choose **Approve & submit** only if the displayed change is acceptable. Choose
   **Reject** and give a reason if it is not. If the human verification has
   expired, sign in again before making the decision.
5. Follow the same operation to its terminal result and read back the changed
   resource. Approval authorizes execution; it does not prove that execution
   succeeded. Keep a failed or cancelled result with the original reference.

For publication, also check the returned viewer link and the saved version it
serves. A public map document does not automatically make its data dependencies
public. See [publish and share a saved map](../workflows/publish-share-map.md).

## When the request starts in MCP

Have the MCP agent submit the change and report the returned proposal identity
and status. For access-policy, layer metadata and publish changes the tool
files the proposal itself. Make the human decision in Console, then let the agent
observe that same proposal. Do not give it an approval API key or ask it to
impersonate your Console session.

An MCP client that supports URL-mode elicitation can take you straight to the
proposal: when the server sets `Mcp:ApprovalConsoleUrl` (the quickstart with
Console sets it), the client offers to open the Console approval page for that
proposal. Opening it is not approval.
Review and decide in Console as above, and the agent then reads the result. An
MCP client's local tool-consent dialog is never proof of a Honua approval. See
[Clarification and approval in the client](../connect/ai-agents-mcp.md#clarification-and-approval-in-the-client).

## Migrate an automated approval setup

API keys and agent bearer credentials cannot approve or reject a proposal under
the new model, even if they have an approval-related scope. Keep automation responsible for
submission and observation, and route the pending proposal to a person signed
in to Console. Existing administrative grants still apply to that person.

Do not replace a refused approval with a direct mutation or a new proposal to
evade policy. If the resource changed, review a fresh proposal for the new
revision rather than transferring the old decision.

## Troubleshooting

- **Approval denied:** verify the environment, interactive sign-in, and approval
  grant. Adding scopes to an API key does not create a human session.
- **Requester approval refused:** check that the installation includes the
  one-human model. Older separation-of-duties behavior needs the coordinated
  upgrade; do not create a second identity as a workaround.
- **"This server requires a second person to approve changes":** the operator set
  `Operations__Approval__AllowSelfApproval=false`, and you requested the change, or
  created or rotated the API key that requested it. Ask another approver. If the
  message says the server has no record of who received the key, nobody can approve
  changes requested with it: create a new key and request the change again. Keys
  created before the server kept this record need replacing in the same way.
- **The proposal is stale, rejected or expired:** retain its outcome. Submit a
  fresh request only after reviewing the current resource and intended action.
- **Approved but not completed:** inspect the operation's failure or pending
  state before retrying. Do not report success from the decision alone.
- **Approved agent tool call refused when it runs:** an approved MCP tool call
  is checked again against the proposing agent when it runs: its scopes, its
  authority limits and the deployment's policy. A call that reads a job also
  needs the agent to have submitted that job with a managed API key that still
  has an administrative grant. An agent signed in through OIDC, or one given job
  access through roles, is refused for now, because that access cannot be
  checked again when the call runs (issue #10244). Use a managed agent API key.

Related: [authentication](authentication.md), [access control](access-control.md),
and [AI agents over MCP](../connect/ai-agents-mcp.md).
