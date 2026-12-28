// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcCoverageImportService
{
    private enum CoverageApplyOutcome
    {
        Completed,
        InterruptedAfterCommit
    }

    private sealed record CoverageApplyContext
    {
        public required OgcCoverageImportRequest Request { get; init; }

        public required Uri ServiceUri { get; init; }

        public required string ServiceType { get; init; }

        public required MigrationInventoryResource Resource { get; init; }

        public required CoverageClassification Classification { get; init; }

        public OgcCoverageImportTarget? Target { get; init; }

        public required string TargetName { get; init; }

        public required string[] DeclaredCrs { get; init; }

        public required string[] DeclaredBands { get; init; }

        public required MigrationManifestTargetResource ManifestTarget { get; init; }

        public required List<MigrationManifestReviewItem> ManualReviewItems { get; init; }

        public required List<OgcCoverageImportRecord> Records { get; init; }

        public required List<MigrationManifestTargetResource> Targets { get; init; }
    }

    private async Task<CoverageApplyOutcome> ApplyCoverageAsync(
        CoverageApplyContext apply,
        CancellationToken cancellationToken)
    {
        if (apply.Target?.LayerId == null)
        {
            RecordMissingTargetLayer(apply);
            return CoverageApplyOutcome.Completed;
        }

        if (cancellationToken.IsCancellationRequested && HasImportedCoverage(apply.Records))
        {
            RecordInterrupted(apply);
            return CoverageApplyOutcome.InterruptedAfterCommit;
        }

        OgcCoverageImportRecord record;
        try
        {
            record = await DownloadAndImportAsync(apply, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && HasImportedCoverage(apply.Records))
        {
            RecordInterrupted(apply);
            return CoverageApplyOutcome.InterruptedAfterCommit;
        }

        apply.Records.Add(record);
        apply.Targets.Add(apply.ManifestTarget with
        {
            Action = record.Action switch
            {
                "imported" => "imported",
                "failed" => "failed",
                _ => apply.ManifestTarget.Action
            }
        });
        return CoverageApplyOutcome.Completed;
    }

    private static bool HasImportedCoverage(List<OgcCoverageImportRecord> records)
        => records.Any(static record => string.Equals(record.Action, "imported", StringComparison.Ordinal));

    private static void RecordMissingTargetLayer(CoverageApplyContext apply)
    {
        var warning = $"Coverage {apply.Resource.Name} cannot be imported: no target layer was supplied.";
        apply.ManualReviewItems.Add(new MigrationManifestReviewItem
        {
            SourceId = apply.Resource.Id,
            Kind = apply.Resource.Kind,
            Code = "OGC_COVERAGE_TARGET_LAYER_MISSING",
            Severity = "manual-review",
            Reason = warning,
            ManualSteps = ["Provide targets[<coverage>].layerId before applying this coverage import."]
        });
        apply.Records.Add(new OgcCoverageImportRecord
        {
            SourceCoverageId = apply.Resource.Name,
            TargetCoverageName = apply.TargetName,
            OutputFormat = apply.Classification.OutputFormat,
            Classification = apply.Classification.Severity,
            Action = "skipped",
            DeclaredCrs = apply.DeclaredCrs,
            DeclaredBands = apply.DeclaredBands,
            Warnings = [warning]
        });
        apply.Targets.Add(apply.ManifestTarget with { Action = "manual-review" });
    }

    private static void RecordInterrupted(CoverageApplyContext apply)
    {
        apply.Records.Add(new OgcCoverageImportRecord
        {
            SourceCoverageId = apply.Resource.Name,
            TargetCoverageName = apply.TargetName,
            OutputFormat = apply.Classification.OutputFormat,
            Classification = apply.Classification.Severity,
            Action = "failed",
            DeclaredCrs = apply.DeclaredCrs,
            DeclaredBands = apply.DeclaredBands,
            TargetLayerId = apply.Target!.LayerId!.Value,
            ErrorMessage = "The coverage import was interrupted before this coverage completed.",
            FailureKind = OgcCoverageFailureKinds.Data
        });
        apply.Targets.Add(apply.ManifestTarget with { Action = "failed" });
    }
}
