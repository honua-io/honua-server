# Operate an AWS Launch Stack install

The install is one CloudFormation stack: ECS Fargate, RDS PostgreSQL, S3 and CloudFront. Everything it owns changes through a stack update. Read the stack's outputs first; they name every resource used here.

## Connect

Use `/mcp` on the host in `HonuaUrl` with an agent key that a person created in Console, sent as `X-API-Key`. There is no separate management endpoint. No `/mcp` can be deliberate: `Mcp=Off` removes it, and `AdminAccess=IpAllowlist` limits it to listed addresses. Do not widen either without the owner's decision.

## Where to look

- Server findings and jobs: `/mcp?view=operate`.
- Alarms and watchdog reports go to the operations email. Nobody receives them until someone confirms the subscription named in `ConfirmOperationsEmail`.
- Server logs: `ApplicationLogsUrl`.
- `WatchdogStatus` says whether the outside watchdog runs. At most it does a rolling restart or starts a stopped database.

The server cannot see its certificate, web firewall, load balancer, network routes or image pulls. A clean `honua_ops_findings` does not clear them.

## When `/mcp` does not answer

Use the person's read-only AWS access; never ask them to paste credentials. Stop at the first check that explains the outage:

1. Stack status and the latest failed stack event.
2. ECS service events and the reason the last task stopped: image pull, missing secret, failed start.
3. Load balancer target health.
4. RDS instance status and free storage.
5. Server logs from the time it began.
6. Certificate status, DNS and web firewall blocks when the tasks and targets are healthy.

Report the cause and the stack change that fixes it. If a health path answers and only `/mcp` does not, check the key, `Mcp` and `AdminAccess` before anything else.

## Upgrade

An upgrade is a stack update to a newer published template, or a new `ServerImageUri` digest. The MCP upgrade and rollback proposals are for the Compose install; do not use them here.

1. Create a change set and show the person what it replaces. They run it, with CloudFormation rollback on (`--no-disable-rollback`).
2. The stack takes a database snapshot named `DB-pre-upgrade-TIMESTAMP` before new tasks start. Confirm that it is `available`.
3. The upgrade is done when the stack is `UPDATE_COMPLETE`, the targets are healthy and `honua_ops_findings` shows nothing new.

## Failed upgrade

Database migrations only go forward. Putting the old image back does not undo them.

- `UPDATE_ROLLBACK_COMPLETE`: the previous image serves. Fix forward with a corrected image or template.
- `UPDATE_ROLLBACK_FAILED`: if the stack events show that `Service` never started updating, fix the failed resource and continue the rollback. Otherwise restore the pre-upgrade snapshot first. The restore loses every write made after the snapshot, so a person decides.

Follow [backup and restore](https://honua.gitbook.io/honuaio/deploy-and-operate/honua-server/deploy-and-operate/backup-and-restore#recover-from-update_rollback_failed) for the restore procedure. Its steps are the only changes to stack resources outside CloudFormation. A person runs them.

## Never

- Change a stack resource by hand, in the AWS console or CLI, except in the failed-upgrade procedure above. The next update can undo it or fail on it.
- Turn off deletion protection, a backup or the web firewall to get past an error.
- Delete a retained key, snapshot, bucket or secret. Without its keys a restored database cannot be read.
- Delete and recreate the stack to fix a fault.
