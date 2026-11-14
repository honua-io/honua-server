# Running release image history

For ECS deployments, pass the complete immutable task image reference in
`Deployment__ImageUri`, for example
`registry.example/honua/server@sha256:<64 lowercase hexadecimal characters>`.
Use the image selected for that task architecture. A tag, commit SHA, or bare
digest does not identify an immutable repository image and is not recorded.
The ECS deployment adapter updates this setting alongside the selected
container image during promotion or rollback; sidecar settings remain intact.

On startup, the server records the image and its release version in PostgreSQL
`honua.release_image_history`, independently of CDN configuration. Recording
retries transient database failures. Rolling tasks and a rollback to an already
observed image retain its original timestamp; an image appears once. The table
is additive and does not change application data.

Read the observed images with database operator tooling:

```sql
SELECT image_uri, release_version, first_seen_at
FROM honua.release_image_history
ORDER BY first_seen_at DESC, image_uri;
```

An observation proves only that a process started with the configured image.
It does not certify health, traffic service, or rollback compatibility. Select
rollback targets only after the deployment health checks and the N−1 schema
compatibility gate pass. Keep the previous immutable task revision available.

The N−1 gate must bind the preceding published release to its admitted server
image using that release's finalized manifest. Missing or contradictory release
evidence is a blocked qualification; a nightly image or an older convenient
release cannot substitute for the preceding release.
