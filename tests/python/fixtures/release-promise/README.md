# Release promise receipt contract fixture

These files are copied unchanged from honua-release commit
`3b721999926682cb11176ce468185ccbe790eba6` (committed 2026-12-18):

| File | Source path | sha256 |
|---|---|---|
| `release-promise.v2.json` | `certification/release-promise.v2.json` | `698d5c2c6003f0b321dab0a4e142a394a90491bc212a3c5ec6897500898dd0c4` |
| `release_promise_v2.py` | `tools/release_promise_v2.py` | `0457a52bd40f6823d07268ece8d09a03af4b37d23ec6ade2a0b7131f1470362a` |
| `execution_order.py` | `certification/execution_order.py` | `23ca275c3ce43c8d392534d324b1a19e4a8da9eca3c57c354f205f02a1c199d5` |

`release_promise_v2.py` is the evaluator that admits a release candidate from
`honua.release-promise-receipt/v2` receipts; the receipt has no separate JSON
Schema. `scripts/ci/release_promise_receipt.test.py` loads it with
`execution_order.py` and two constants it imports from other honua-release
modules (`SDK_COMPONENTS`, `static_bundle.KIND`, copied from the same commit),
then judges the receipts `scripts/ci/release_promise_receipt.py` writes for the
`full-ci` and `cite` rows exactly as release admission does.

These are test input, not a second contract. Refresh all three files together
from one honua-release commit and update the table when the release contract or
its receipt rules change. Set `HONUA_RELEASE_CHECKOUT` to a honua-release
checkout to run the same tests against its current evaluator instead.
