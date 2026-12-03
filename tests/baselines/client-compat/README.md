# Client compatibility contract manifest

`expected-pairs.json` declares the `(client_lane, protocol)` pairs that the
`docker/client-compat` matrix produces `.cert.json` envelopes for on each
nightly run.

Run envelopes (`.cert.json`) are generated in CI and published as workflow
artifacts under `artifacts/client-interop/` rather than committed to git.
