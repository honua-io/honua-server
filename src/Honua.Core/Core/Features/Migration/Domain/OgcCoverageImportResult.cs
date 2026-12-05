// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
namespace Honua.Core.Features.Migration.Domain;

public sealed record OgcCoverageImportResult
{
    public required MigrationManifestArtifact Manifest { get; init; }

    public OgcCoverageImportRecord[] Records { get; init; } = [];

    public bool ApplyMode { get; init; }

    public bool DryRun { get; init; }

    public MigrationCoverageStyleDiagnostic[] StyleDiagnostics { get; init; } = [];
}

public sealed record OgcCoverageImportRecord
{
    public required string SourceCoverageId { get; init; }

    public required string TargetCoverageName { get; init; }

    public required string OutputFormat { get; init; }

    public required string Classification { get; init; }

    public required string Action { get; init; }

    public string[] DeclaredCrs { get; init; } = [];

    public string[] DeclaredBands { get; init; } = [];

    public long ByteCount { get; init; }

    public long? RasterId { get; init; }

    public int? TargetLayerId { get; init; }

    public string[] Warnings { get; init; } = [];

    public string? ErrorMessage { get; init; }

    // Why a failed coverage failed; one of OgcCoverageFailureKinds.
    public string? FailureKind { get; init; }
}

/// <summary>Why a coverage import record failed.</summary>
public static class OgcCoverageFailureKinds
{
    /// <summary>The source service could not be reached or answered an error status.</summary>
    public const string SourceUnavailable = "source_unavailable";

    /// <summary>The source service did not answer in time.</summary>
    public const string SourceTimeout = "source_timeout";

    /// <summary>The downloaded coverage could not be imported.</summary>
    public const string Data = "data";

    /// <summary>Whether the failure lies with the source service rather than the coverage data.</summary>
    public static bool IsSource(string? failureKind) => failureKind is SourceUnavailable or SourceTimeout;
}
