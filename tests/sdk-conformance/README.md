# Cross-SDK conformance suite

One scenario list and one seeded dataset that every Honua SDK runs against a live server. An SDK reports what it
observed; the assertions compare those observations with an answer key that is computed in SQL and never through the
Honua API.

| File | Purpose |
|---|---|
| `scenarios.v1.json` | The scenarios: reads R01 to R17, UI U01 to U03, writes W01 to W10 |
| `scenarios.schema.json` | The shape of that file |
| `test_*.py` | Checks on the list |

The offline fixture under `scripts/ci/fixtures/sdk-contract` is the unit tier and stays separate.

## Reading a scenario

- `tier` says when it runs: `pr`, `nightly` or `candidate`. `tierOverrides` moves some combinations to another tier.
- `appliesTo` names the SDKs and transports. Run the scenario on every listed transport the SDK supports.
- `requires` names what the environment must provide, for example `fault-proxy` or `offline-sync`.
- `parameters` lists values. Run the scenario once for every combination.
- `observations` are the values the runner reports, by name and type.
- `assertions` compare an observation with `expected`: a `key` in `expected.json` (dotted path, list positions
  counted from 0), a literal `value`, or another `observation` of the same run. An assertion with `when` applies only
  to matching parameter values. `anyOf` passes when every check of at least one alternative passes.

| Operator | Passes when |
|---|---|
| `equals` | The values are equal. Numbers compare by value, objects by member, lists by order |
| `atLeast` | The observation is greater than or equal to the expected value |
| `within` | The absolute difference is at most `tolerance` |
| `verticesWithin` | Both vertex sets match one to one, each x and y within `tolerance`. Start point and direction do not count |
| `strictlyIncreasing` | Each number is greater than the one before, and there are at least two |

Hash formats, all SHA-256 over UTF-8 text in lower-case hexadecimal:

- **Id hash:** the numbers in ascending numeric order as decimal text, joined with commas, without spaces.
- **Replica row hash:** one entry per row in ascending id order, joined with commas. An entry is
  `objectid|globalid|name|status|amount`, with `globalid` in lower case.

Values that can exceed 2^53, and decimal sums, are strings in `expected.json`.

## Versioning

`version` is `major.minor.patch`.

- A new scenario, or a new SDK or transport on an existing one, raises the minor version.
- A changed or removed assertion, or a changed row in the seed, raises the major version and starts a new
  `scenarios.v2.json`.
- A wording change that does not alter what a runner does raises the patch version.

## Tests

```bash
python3 -m pytest tests/sdk-conformance
```
