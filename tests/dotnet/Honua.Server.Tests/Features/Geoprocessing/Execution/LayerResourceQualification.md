# Layer resource qualification

The 2026.1 whole-catalog GP GA promise requires bounded execution as well as
correct results. `qualify_layer_bounds.py` runs the production OGC execution API,
PostGIS source reader and Redis job runtime in a disposable one-CPU, 1 GiB
deployment of an exact image digest. It publishes the fixture with the repository's
canonical metadata seed, then restarts the server before execution so the declared
configuration and catalog are read from durable state.

```bash
python3 tests/dotnet/Honua.Server.Tests/Features/Geoprocessing/Execution/qualify_layer_bounds.py \
  --image ghcr.io/honua-io/honua-server@sha256:<manifest-pinned digest> \
  --receipt /tmp/layer-resource-receipt.json
```

Port 18459 must be free, or supply `--port`. The runner retains timestamped server
logs next to the receipt and removes its containers and volumes even when
qualification fails. Python optimization flags are rejected because assertions are
the oracle. Run it on a host without other heavy work: serving probes and job
submission keep a 10-second bound.

## Limit profile

The literal fixture has two area-4 squares overlapping by area 1, a second layer
with the same squares for joining, and one 1,001-vertex ring. The configured
`MaxTopologyWork=39` is below both the dissolve admission cost
`10 x ceil(log2 10) = 40` and the join cost `20 x ceil(log2 20) = 100`. Buffer intermediates also exceed that work
budget. A passthrough job must return exactly the two original polygon coordinate
arrays, the original `objectid` attributes and the expected process/count metadata,
read back over the client-facing contract (`GET /ogc/processes/jobs/{id}/results`).
The admin console job-artifacts view is asserted to list exactly one artifact for the
same job, but it is no longer the source of the payload: since #4845 it redacts inline
`data:` references, so it attests that the artifact exists without carrying its bytes.
The oversized ring and each
topology refusal must reach terminal failure with an actionable message after
exactly one execution attempt, read from the server's job log. Concurrent
FeatureServer count queries must keep returning exactly 2.

## Deadline and dismissal profiles

The runner then recreates the server from configuration with budgets that admit a
spatial join of two 6,000-feature layers of overlapping five-vertex diamonds: 36
million exact predicate calls, well beyond any deadline below on one CPU, and
its 60,000 vertices inside `MaxTopologyWork`.

- `elapsed-time-limit` (`MaxLayerExecutionSeconds=8`): the job fails naming the
  setting, after one attempt that lasts at most the deadline plus 4 seconds.
- `dismiss-running-join` (recreated again with `MaxLayerExecutionSeconds=300`, so
  only dismissal can stop the join): the join is dismissed while it is computing,
  with container CPU at 50% or more and the job still `running`. From just before the
  `DELETE` request, the job must reach `dismissed` and container CPU must fall below
  50% within 10 seconds. The job is then observed for 45 seconds after dismissal,
  past the default policy's 30-second first retry, and must still be dismissed with
  one attempt.

## Receipts

Qualification receipts are written to the caller-supplied `--receipt` path
(for example `/tmp/layer-resource-receipt.json` or a CI workflow artifact)
rather than committed to git.
