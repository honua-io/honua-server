; Unshipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
HN0001 | Honua.DataIntegrity | Error | CommitAsync called with a live CancellationToken
HN0002 | Honua.Security | Info | Interpolated expression assigned to CommandText without an allowlisted SQL helper (promote after @sql-interp-audit spec convergence; Refs #11245)
HN0003 | Honua.DataIntegrity | Info | Init-only reference collection property with default empty initializer without null-coalescing setter (1,027 pre-existing src/ hits tracked in #11248; promote after baseline drain)
HN0004 | Honua.DataIntegrity | Info | Live CancellationToken reused after DbTransaction commit (~11 pre-existing src/ hits tracked in #11248; promote after triage)
HN0005 | Honua.Aot | Error | Reflection-based generic JsonSerializer overload called in AOT-eligible assembly
HN0006a | Honua.Security | Info | Broad catch swallows ResourceAccessDeniedException at request boundary (promote to Error after #11253/#11263/#11273/#11277 land; Refs #11245)
HN0006b | Honua.Security | Info | Resource access check missing field-mask refusal check in same method (promote to Error after #11253/#11263/#11273/#11277 land; Refs #11245)
