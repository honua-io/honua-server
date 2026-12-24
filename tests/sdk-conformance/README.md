# Cross-SDK conformance suite

One scenario list and one seeded dataset that every Honua SDK runs against a live server. An SDK reports what it
observed; the assertions compare those observations with an answer key that is computed in SQL and never through the
Honua API.

| File | Purpose |
|---|---|
| `scenarios.v1.json` | The scenarios: reads and processes R01 to R32, UI U01 to U04, writes W01 to W10 |
| `scenarios.schema.json` | The shape of that file |
| `seed.py`, `seed/*.sql` | Creates the services `sdk_conformance`, `sdk_conformance_crossed` and `sdk_conformance_processes` and writes `expected.json` |
| `faults/server_edit.sql` | Changes the `replica` layer on the server between a client's pull and push |
| `assertions.py` | Evaluates one run: the operators and the `anyOf` and `when` rules, as code |
| `faults/proxy.py`, `faults/exchange.py`, `faults/fault_rules.py`, `faults/content.py` | The fault proxy between a client and the server |
| `faults/http2.py`, `faults/http2_proxy.py`, `faults/grpc_messages.py` | The same proxy for HTTP/2, which native gRPC speaks |
| `faults/second_origin.py` | A second origin that records what it receives |
| `cases.py` | The combinations each SDK runs at each tier |
| `nightly_gate.py`, `pin_drift.py` | Watch the nightly runs and the pins of the SDK repositories |
| `check_results.py` | Decides whether an SDK's results are complete and green |
| `results.schema.json` | The results file that every SDK runner writes |
| `sdks.v1.json`, `sdks.schema.json` | The transports each SDK supports, and its read paths on each |
| `gaps.v1.json`, `gaps.schema.json` | The known gaps of all SDKs |
| `environment.py`, `server.lock.json` | Starts everything a run needs, with the images named in the lock file |
| `live_environment.py` | Checks on a running environment, over HTTP |
| `process_runs.py` | R22 to R28 over HTTP without an SDK, for those checks |
| `test_*.py` | Checks on the list and the seed |

A green run says nothing about these:

- **The WFS, GML and catalog clients** that some SDKs ship. Each SDK ships a different set, and no transport of the suite is
  common to them.
- **The colours of a map.** How values fall into classes is a choice of the SDK, so SQL has no answer to compare with.
- **An editor's second Save when the first sent nothing.** U03 already fails on the first.
- **Replies of other servers that mark a capped page in their own way.** The suite runs against the Honua server. R18
  covers the harder case, a reply without any mark.

An SDK repository uses the suite through an action, as [below](#in-another-repository).

The offline fixture under `scripts/ci/fixtures/sdk-contract` is the unit tier and stays separate.

## Reading a scenario

- `tier` says when it runs: `pr`, `nightly` or `candidate`. `tierOverrides` moves some combinations to another tier; its
  `when` can name a parameter, or `transport` with a value from `appliesTo`.
- `appliesTo` names the SDKs and transports. Run the scenario on every listed transport the SDK supports.
- `exceptions` lists combinations that cannot occur, with the reason. Its `when` works like the one in `tierOverrides`. No
  SDK runs them.
- `requires` names what the environment must provide, for example `fault-proxy` or `offline-sync`.
- `parameters` lists values. Run the scenario once for every combination.
- `observations` are the values the runner reports, by name and type.
- `assertions` compare an observation with `expected`: a `key` in `expected.json` (dotted path, list positions
  counted from 0), a literal `value`, or another `observation` of the same run. An assertion with `when` applies only
  to matching parameter values. `anyOf` passes when every check of at least one alternative passes; `when` belongs on the
  assertion, not on a check inside `anyOf`.
- `variants` holds the assertions, and `observations` if they differ, that count instead for some combinations, and why.
- `optional` gives the reason why no SDK has to report the scenario yet. The checker still judges a result that one reports.

| Operator | Passes when |
|---|---|
| `equals` | The values are equal. Numbers compare by value, objects by member, lists by order |
| `atLeast` | The observation is greater than or equal to the expected value |
| `atMost` | The observation is less than or equal to the expected value |
| `lessThan` | The observation is less than the expected value |
| `within` | The absolute difference is at most `tolerance` |
| `verticesWithin` | Both lists walk the same ring, each x and y within `tolerance`. Start point and direction do not count, the order along the ring does, and a ring is given without the closing vertex that repeats its first |
| `backsOff` | There is one number for each position of `lower` and `upper`, and it lies between them. With random jitter a number may be smaller than an earlier one, but by no more than half, and the last is at least twice the first |

Every operator fails on a missing observation, on one that is not of its declared type, and on a number that is
infinite or not a number. A boolean is not a number.

Every run reports every observation, and the assertions constrain each of them for every combination of parameter
values and in every alternative. An alternative that accepts partial data or a gap still bounds the result: what is
shown must equal what the recorded traffic delivered or the total of the whole layer, and it cannot be empty.

A count that has no single right value has a lower and an upper bound. The upper bound is a limit on runaway requests or
events, with room for retries and for requests that read metadata.

Hash formats, all SHA-256 over UTF-8 text in lower-case hexadecimal:

- **Id hash:** the numbers in ascending numeric order as decimal text, joined with commas, without spaces.
- **Replica row hash:** one entry per row in ascending id order, joined with commas. An entry is
  `objectid|globalid|name|status|amount`, with `globalid` in lower case.

Values that can exceed 2^53, and decimal sums, are strings in `expected.json`.

## Tiers

| Tier | When it runs | Scenarios | Server image | SDK |
|---|---|---|---|---|
| `pr` | Every pull request of an SDK repository | All but the slowest and those that need a live stream | `server.lock.json` | The commit |
| `nightly` | Every night on the default branch | All that apply | `server.lock.json` | The commit |
| `candidate` | On a release candidate | All that apply | The candidate digest, which is required | The published package |

A nightly failure has to stop the next pull request. The required job of an SDK repository therefore has this step, and
the permission `actions: read`:

```yaml
- uses: honua-io/honua-server/.github/actions/sdk-conformance/nightly-gate@<commit>
  with:
    workflow: conformance-nightly.yml
```

It fails when the last nightly run on the default branch is red, cancelled (as a run that hits its time limit is),
being run again, older than three days or missing. To repair a red
nightly run, dispatch the nightly workflow on the branch of the pull request: when its last run on the head commit is a
success, the gate opens.
Add the step only after the nightly workflow has succeeded once.

For a candidate, the SDK repository installs its published package, passes `tier: candidate` and the digest as
`server-image`, and writes `packageVersion` in the results file. In this repository the workflow
`sdk-conformance-candidate.yml` checks the environment itself on that digest.

## Drift

`sdks.v1.json` holds `requiredCases`, the number of combinations each SDK runs at each tier. The checker and the tests
compare it with the scenario list, so a change that adds or drops combinations has to state the new numbers.

Every Monday `sdk-conformance-drift.yml` reads the commit that each SDK repository pins. It fails, and so files an issue,
when a pin lacks a change to the suite that landed more than 14 days ago, is not a full commit id of the default branch,
or is missing.

## Versioning

`version` is `major.minor.patch`.

- A new scenario, or a new SDK, transport or parameter value on an existing one, raises the minor version.
- A new layer in the seed, an exception, or a corrected assertion that no SDK could pass or that refused a right
  outcome raises the minor version too.
- A variant that corrects how some combinations are judged, with the reason in its description, raises the minor version.
  So does removing a variant that excused a run which proved nothing.
- An observation that proves that the fault of a scenario took place, with its assertion, raises the minor version.
- Any other changed or removed assertion, or a changed row in the seed, raises the major version and starts a new
  `scenarios.v2.json`.
- A new process in the list of processes, or a scenario that stops being `optional`, raises the minor version.
- A wording change that does not alter what a runner does raises the patch version.

## Seeding

The server owns the schema, so start it against an empty PostGIS database first and wait for `/healthz/ready`. Then:

```bash
python3 -m pip install -r tests/sdk-conformance/requirements.txt
python3 tests/sdk-conformance/seed.py seed --dsn "host=localhost user=honua password=honua dbname=honua_test"
```

`seed` writes `artifacts/sdk-conformance/expected.json`, or the path given with `--expected-out`. It exits
with status 1, writes no file and rolls the database back when a row count differs from the scenario list or a
scenario refers to a key that is missing or empty in the answer key, or when the server edit changed nothing. It can
run again at any time and gives the same bytes. It finds the features table in the schema `honua` or, on older server
images, `public`. A running server picks the service up without a restart. The seed also republishes every other service in the legacy catalog tables, as `tests/seed/base-schema.sql`
does, so use a database that holds test data only. Every command refuses a database whose name does not contain the word
`test`, or whose metadata has content that no test seed created. `--allow-any-database` skips both checks.

| Layer | Id | Rows | Contents |
|---|---:|---:|---|
| `points_50k` | 72001 | 50,250 | Seven groups, nulls, booleans, times, 64-bit values above 2^53 |
| `points_100k` | 72002 | 100,500 | One number per row |
| `edge` | 72003 | 250 | Ids above 2^53, null geometry, parts and holes, decimals, JSON, null and empty text |
| `zones_utm` | 72004 | 500 | Squares stored in EPSG:26904 |
| `points_filtered` | 72005 | 600 | A permanent layer filter hides 400 more stored rows |
| `editable` | 72006 | 100 | Edits and attachments |
| `replica` | 72007 | 2,500 | Edits and offline sync, with `globalid` as the stable client id |
| `points_900` | 72008 | 900 | Few enough rows for one exported file. Categories, times and amounts that rows share |
| `zones_north_first` | 72009 | 3 | Squares stored in EPSG:3851, whose definition puts northing before easting |
| `crossed_first` | 72011 | 40 | Stored as 72010, in the service `sdk_conformance_crossed` |
| `crossed_second` | 72010 | 60 | Stored as 72011, in the service `sdk_conformance_crossed` |
| `process_points` | 0 | 90 | Stored as 72021. A permanent layer filter hides 60 more stored rows |
| `process_zones` | 1 | 12 | Stored as 72022 in EPSG:26904. Zones that overlap, with surplus vertices |
| `process_empty` | 2 | 0 | Stored as 72023 |

The id is the one a client finds in the service. For the first nine layers the stored layer has the same number. The two layers of
`sdk_conformance_crossed` have each other's stored id, so a client that sends the id of one as a stored id gets the rows of
the other. R21 catches that. The `process_` layers are in the service `sdk_conformance_processes`, which counts from zero.
OData and OGC API Features list the layers of all services together, so these two services speak neither.

All layers except `editable` and `replica` refuse edits. Decimal columns are 64-bit floating point, because layer fields have no decimal
type; every seeded decimal has at most 11 significant digits and survives that type.

`reset` restores the `editable` and `replica` rows, deletes attachment records and removes every replica registered on
the service. Run it before each scenario that writes. It does not clear stored idempotency keys, so use new keys on
every run. `server-edit` applies `faults/server_edit.sql`; `layers.replica.afterServerEdit` holds the rows it leaves.

```bash
python3 tests/sdk-conformance/seed.py reset --dsn "$DSN"
python3 tests/sdk-conformance/seed.py server-edit --dsn "$DSN"
```

## Server settings

| Environment variable | Value | Needed for |
|---|---|---|
| `Capabilities__Experimental__sync.offline__Enabled` | `true` | Offline sync: R02, W05 to W08 |
| `Licensing__DevGrantEdition` | `Pro` | The offline sync entitlement `fieldops.offline-sync`. A Production host refuses this setting |
| `ASPNETCORE_ENVIRONMENT` | `Development` | Accepting the edition grant, and the page cap of 2,000 rows that R02 goes above |
| `HONUA_ADMIN_PASSWORD` | any test value | The API key for calls that need an identity |
| `Security__ConnectionEncryption__MasterKey` | any random text | Starting a published image |
| `Public__BaseUrl` | the address of the fault proxy | Links in responses. For R14 the proxy adds its `/gis` prefix to them |
| `Limits__Query__MaxOffset` | `1000000` | R03 at 100 rows per page. The Development settings stop at 100,000 |
| `FileStorage__Provider` | `Local` | Attachments: W09. The Development settings already choose it |
| `Capabilities__Experimental__realtime.feature-streams__Enabled` | `true` | Live updates: W10 |
| `ExecutionAdmission__MaxSubmissionsPerWindow` | `0` | No limit on new jobs. By default a caller may start 20 a minute, and R21 to R28 start more |

Three details of offline sync:

- The capability manifest reports `sync.offline` as available only to a caller that may edit and names a workspace:
  `GET /api/v1/capabilities/manifest?workspaceId=sdk-conformance` with an `X-API-Key` header. An anonymous call, or one
  without `workspaceId`, reports `available: false` with a reason code.
- Creating a replica needs an authenticated caller, even though the service accepts anonymous reads and edits.
- The call `DownloadReplicaPage` refuses a page size above 500. R02 also asks for larger pages, and the SDK
  has to split them, not the runner.

## Geoprocessing

`processes` in the scenario list names every process of the server that takes a layer, with the scenario that covers it
or, as `notRun`, why none does. The checker fails when an SDK with `ogc-processes` does not have to run a scenario that
the list names. The live checks fail when the server describes a process with a layer that the list lacks.

R21 to R28 run on named layers. R22 to R28 take the parameter `input`:

| Input | Layer | What it finds |
|---|---|---|
| `crossed` | `crossed_first` | A layer id taken for a stored id |
| `projected` | `process_zones` | Coordinates or distances in the wrong system |
| `filtered` | `process_points` | The permanent filter left out |
| `twoFilters` | `process_points` with a `where` | One of the two filters left out |
| `selection` | `process_points` with a `where` and selected ids | A selection that replaces the filters, or the reverse |
| `noMatch` | `process_points` with a `where` that no row meets | An empty input that fails, hangs or takes every row |
| `emptyLayer` | `process_empty` | The same for a process that takes no filter |

`processes.<process>.<input>` in `expected.json` holds what to send and what has to come back, so one runner function can
serve every input of a process. The seed computes the answers in PostGIS, never with an SDK or with a job.

R27 reads the dataset `conformance-zones`, which the seed registers for the layer `process_zones`.

R28 publishes a new layer in the service of its source at every run. Another seed takes these layers out of the service again and leaves their rows in the database.

R29 to R32 cover the life of a job. They are `optional`, and the environment does not provide the `server-restart` and
`layer-unpublish` that R31 and R32 require. Their job takes about 20 seconds on a workstation.

The raster and terrain processes need the native raster worker, an image of its own that the environment does not start.

## Fault proxy and second origin

Point the SDK at the proxy. It forwards everything until a test arms a fault on the control port:

```python
fault = {"id": "lost", "kind": "drop-response", "times": 1, "match": {"method": "POST", "path": "/applyEdits$"}}
urllib.request.urlopen(f"{proxy_control_url}/faults", data=json.dumps(fault).encode())
```

| Kind | What the client sees | Parameters |
|---|---|---|
| `drop-response` | The server answers, so it has committed, and the connection is reset without a reply | |
| `respond` | This reply, without the server: 503, 401, or 200 with an error body | `status`, `body` (text or JSON), `headers` |
| `refuse` | A connection reset before the server sees the request | |
| `hold` | The reply after a later request that matches `releaseAfter` has its own | `releaseAfter`, `timeoutSeconds` (30) |
| `next-link` | The reply with every next link pointed at the second origin | |
| `redirect` | A redirect to the same path on the second origin | `status` (307) |
| `cut` | A stream that breaks off after so many bytes, or after so many events that contain `eventText` | `afterBytes`, or `afterEvents` and `eventText` |
| `delay` | The reply after a pause | `milliseconds` |
| `cap` | The first rows of a FeatureServer layer, and nothing that says more exist | `rows` |

- `times` is a number, 1 by default, or `until-cleared`.
- `match` and `releaseAfter` hold a `method` and regular expressions for `path`, `query` and `body`, the last two
  after percent-decoding. The path is without the prefix. A preflight takes a fault,
  or releases a held reply, only when `method` is `OPTIONS`.
- A request takes the first armed fault that matches. A `next-link` without a next link, or a `cut` that lies beyond the
  end, does not count. Neither does a fault other than `delay` on a reply that the server breaks off. A response that
  was cut does not release a held one.
- A `cap` acts on a query for rows that names no page size, no ids and no statistics. It asks the server for that many
  rows, so it works the same whatever the server does with such a query, and takes `exceededTransferLimit` out of JSON.
  Without that mark a JSON reply is an error or the whole answer, so it stays as it is and does not count. Neither does a
  reply in another format, apart from Arrow and Parquet, which always count. A body other than a URL-encoded form takes no `cap`.
- The API is also served under `/gis`. There, links and redirects in responses carry the prefix.

Native gRPC uses the same address, faults and log. A client that opens the connection with the HTTP/2 preface gets HTTP/2
without TLS, and its calls go to the gRPC endpoint of the server. There:

- `drop-response`, `refuse` and `cut` end the whole connection, as a lost connection does, and with it every other call on it.
- `respond` with the status 503 or 401 is `UNAVAILABLE` or `UNAUTHENTICATED` to a gRPC client. For an error that comes with
  the status 200, which R11 needs, send it the gRPC way: `"headers": {"Content-Type": "application/grpc",
  "grpc-status": "13", "grpc-message": "..."}` and no `body`.
- `delay` pauses before every message, because each message of a stream is a page.
- `next-link` and `cap` never act, because a reply has no links and a call is no FeatureServer query.
- A path prefix comes before the name of the gRPC service, as in `/gis/geospatial.v1.FeatureService/QueryFeatures`.

| Control request | Effect |
|---|---|
| `POST /faults`, `GET /faults`, `DELETE /faults` | Arm one, list all with `fired` and `remaining`, or clear all, their counts included, and release held replies |
| `GET /log`, `DELETE /log` | Read the request log, or start it afresh. The file keeps everything |
| `PUT /credentials` with `{"values": [...]}` | Replace the secrets to look for, for example after a client obtained a token |
| `GET /health` | Answers when ready |

The second origin answers every request with an empty result, or a gRPC call with an empty message, and has the same
control requests except `/faults`.

Both logs hold a `request` entry when a request arrives and, with the same `sequence`, a `response` entry before its last
byte leaves. A request has the time, method, path, `queryNames`, `headerNames`, `headerSha256` and `credentialIn`: which
of path, query, header and body hold a configured secret. Values are never logged, and a path or a name that holds a
secret is `[redacted]`. `headerSha256` has the SHA-256 of an `Idempotency-Key` as `idempotency-key`. A gRPC edit carries
its key in the message, and that key is there in the same way, over HTTP/2 and over gRPC-Web. A response of the proxy
has `status`, `upstreamStatus`, `outcome` and the `fault` that acted. After a `hold`, `releasedBy` is `later-response`, `timeout` or `cleared`.

The `outcome` is `forwarded`, `answered-by-proxy`, `response-dropped`, `connection-refused`, `stream-cut`, `client-gone` when
the client left before its reply was sent, or `upstream-failed`. A client that leaves while its reply is held is logged
when the hold ends, so the time of that entry is not the time it left.

Not covered:

- **HTTP/2 with TLS, and streams from the client.** The proxy sends a call on when the client has finished it.
- **Path prefixes on the server.** The proxy adds `/gis` to links itself, so R14 tests the SDK and not how the server
  builds links when `Public__BaseUrl` has a path.
- **WebSocket.** An upgrade is answered with 501. W10 runs over server-sent events.
- **A closed port.** `refuse` accepts the connection and resets it.

## Results and known gaps

A runner writes one file in the shape of `results.schema.json`, with one result for every combination of scenario,
transport and parameter values. The file goes to a CI artifact and never into a repository.

```json
{"sdk": "python", "suiteVersion": "1.0.0", "results": [
  {"scenario": "R02", "transport": "odata", "parameters": {"pageSize": 100, "path": "read"}, "status": "passed",
   "observations": {"rowCount": 50250, "idsSha256": "..."}, "durationSeconds": 4.2}]}
```

```bash
python3 tests/sdk-conformance/check_results.py results.json --sdk python --tier pr --expected expected.json
```

What applies to an SDK is the intersection of the scenario list and `sdks.v1.json`. That file lists every transport the
SDK ships and, for each, the values of the parameters `readPath`, `path` and `source` it can run there. A combination
applies when all of its values are listed for its transport, so `offline-download` runs on `grpc` only for an SDK that can
download a layer over gRPC. An SDK that gains a transport or a read path adds it there. `notApplicable` gives the reason for each transport that a scenario
asks of the SDK and the SDK does not ship, such as `ogc-processes` without a geoprocessing package. `missingRunners`
names the scenarios of the suite version an SDK pins that its runner has no code for, with the reason. A scenario of a
newer version is not listed, because no runner has it before the SDK moves its pin. Neither is anything of an SDK
without a pin. The list excuses nothing: these scenarios stay required, so that SDK is red at their tier.

The checker evaluates the observations itself, so a result that says passed can still fail; one that says failed or
skipped never passes. It fails when a combination that applies at the tier is missing, skipped or red, and on a result
that is not in the scenario list. The tier `nightly` includes `pr`, and `candidate` includes both.

A gap in `gaps.v1.json` excuses one scenario on one transport for one SDK, or with `parameters` only some of its
combinations. Its `cause` is `sdk` or `server`. It has a ticket and lasts at most 30 days from `added`.

With `observations` a gap excuses only the values it names, and the rest of the scenario still has to be right. Use it
whenever one missing capability or server defect spoils part of a scenario, so that a defect in the SDK next to it stays
visible. Several gaps can then share a combination, each with its own ticket. The cause `sdk` stands for a capability that the
SDK does not have yet, as its ticket records. A wrong answer from a capability it does have is never a gap.

With `onlyUnanswered` such a gap excuses a missing value and never a wrong one: the result has to say `failed`, give a
`message`, leave the observation out and report no name that the scenario does not have. Use it where the
server cannot give an answer and the SDK has to say so, as for a total over a large layer.

Add `expectedError` to it, with text that only the error in the ticket has, such as its code and subject: the message has to
contain it, so a run that fails for another reason is not excused. The runner has to put in the message what the SDK said.

A gap with `observations` and without `onlyUnanswered` also excuses wrong values. Its optional `reason` says why they are wrong.

An expired gap fails the run. So does a stale one, whose combinations all pass, or one that names an observation that is
right in all of them: remove it, or that name. An SDK repository reads the list at the commit it pins, so it takes a newer
pin first. Only a gap that the newest suite still lists has to change here.

## In another repository

```yaml
- id: conformance
  uses: honua-io/honua-server/.github/actions/sdk-conformance@<commit>
- run: npm run conformance -- "${{ steps.conformance.outputs.environment-path }}"
- if: ${{ always() }}
  uses: honua-io/honua-server/.github/actions/sdk-conformance/verify@<commit>
  with:
    sdk: js
    tier: ${{ steps.conformance.outputs.tier }}
    results-path: results.json
    expected-path: ${{ steps.conformance.outputs.expected-path }}
```

The verify action also stops the containers and helper processes, so run it last and with `always()`. A job that does not
use it, on a runner that outlives the job, has to call `environment.py stop --state-dir "$RUNNER_TEMP/sdk-conformance"`.

The file at `environment-path` holds every address and path, the API key and `dataCommand`, an executable that takes
`reset` or `server-edit`. The server and database images come from `server.lock.json`; the input `server-image` tests a
candidate digest instead. The same script works on a workstation with Docker. The checks need the
packages in `requirements.txt`:

```bash
python3 tests/sdk-conformance/environment.py start --state-dir artifacts/sdk-conformance/run
SDK_CONFORMANCE_ENVIRONMENT=artifacts/sdk-conformance/run/environment.json \
  python3 -m unittest discover -s tests/sdk-conformance -p live_environment.py
python3 tests/sdk-conformance/environment.py stop --state-dir artifacts/sdk-conformance/run
```

The environment covers these values of `requires`: `fault-proxy`, `request-recorder`, `second-origin`, `credential`,
`path-prefix`, `enrichment-dataset`, `offline-sync`, `server-edit`, `feature-streams`, and `layer-export` as a FeatureServer query with
`f=parquet` or `f=fgb`. One such file holds at most 1,000 rows, and the server refuses a query that matches more, so file
sources read `edge` and `points_900`. The SDK's own job provides `browser`, `browser-or-emulator` and `controlled-clock`.

## Tests

```bash
python3 -m pytest tests/sdk-conformance
SDK_CONFORMANCE_DSN="$DSN" python3 -m pytest tests/sdk-conformance
```

The first form needs no database. The second also seeds the database twice, compares the answer keys and checks
`reset`.
