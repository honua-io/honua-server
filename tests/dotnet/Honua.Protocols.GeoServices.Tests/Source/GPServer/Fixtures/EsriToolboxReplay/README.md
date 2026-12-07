# GPServer toolbox replay harness

Replay verification receipts for GPServer SOAP/REST client compatibility are
generated at runtime and uploaded as CI workflow artifacts rather than committed
to git.

See `tests/dotnet/Honua.Protocols.GeoServices.Tests/Source/GPServer/` for the
in-process protocol contract tests covering task catalog discovery, job
submission, complex parameter handling, and SOAP authorization controls.
