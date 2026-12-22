# SDK behavior and coverage

The server owns the behavior cases and the registry of capability keys. This
directory holds test inputs, independent of server seed data or transport.
Copy both versioned files without formatting changes to the paths in
`scripts/ci/sdk_contract.py`. Review changes in all three consumers together.
Keep the old file available during a version transition.

## Reproduce the comparison

Use clean checkouts at the four revisions under review. Run from the server
root with Python 3.

```sh
python3 scripts/ci/sdk_contract.test.py
python3 scripts/ci/sdk_contract.py --dotnet ../honua-sdk-dotnet \
  --python ../honua-sdk-python --js ../honua-sdk-js > sdk-claims.json
```

The weekly and manually dispatched **SDK behavior and declarations** workflow
publishes this report as `sdk-source-claims`. It records revisions, content
digests and every registry key. An absent claim is `unlisted`. A disagreement
means at least two declarations differ between partial and covered. Read each
SDK's notes and entry points before comparing scope. A source declaration
alone cannot establish runtime support.

## Reassess a release

1. Follow each quickstart in a new consumer project using only the installed
   NuGet, wheel or npm packages. Record the commands, SDK commit, package
   versions and digests, runtime, elapsed time, corrections and failure output.
   Ask a second reviewer to reproduce the steps independently.
2. Start from a seeded, digest-pinned server. Discover a service, inspect its
   layer, query it by both service and URL where available, and compare IDs.
   Collect more than one page, apply offset and total limit, and verify a zero
   limit. Use a disposable layer for edit reconciliation. Record unsupported
   workflows explicitly. Test a cancellation and a server error.
3. Repeat against each supported previous baseline. Keep a receipt per
   package and server pair, including failed setups. Inspect compatibility
   and protocol certification results separately.
4. Publish a score with evidence links per category. Weight correctness 25%,
   API design 15%, architecture 15%, testing 15%, clean code 10%, Honua
   vocabulary 10% and usability 10%. An A+ requires at least 97/100,
   independent review, all required runtime checks and no open correctness
   blockers. Leave missing evidence pending.
