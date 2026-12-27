# Archived Day-2 Chaos and Recovery Scenarios

Archived from `scripts/docker/` as part of `#11649`. The harness and its unit tests remain runnable here so unique fault-injection scenarios are preserved while live failure/upgrade gates take over certification.

## Unique Scenarios

1. `scenario_cold_start_postgres_delayed` — server cold start while PostgreSQL starts after a delay.
2. `scenario_concurrent_replicas_migration_lock` — two replicas racing on the startup migration lock.
3. `scenario_postgres_restart_mid_traffic` — PostgreSQL restart while active requests are in flight.
4. `scenario_live_ddl_cached_plan_invalidation` — live DDL schema change invalidating cached query plans.
5. `scenario_backup_wipe_restore_secrets_and_layers` — backup, wipe, and restore of secrets and layers.
6. `scenario_tmpfs_disk_full_bounded_recovery` — bounded failure and recovery under a full `tmpfs`.
7. `scenario_jwks_key_rotation_rate_limited` — JWKS key rotation under rate limiting.
8. `scenario_two_replica_metadata_convergence` — metadata snapshot convergence across two replicas.
