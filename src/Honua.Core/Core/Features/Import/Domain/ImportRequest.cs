// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Import.Reports;

namespace Honua.Core.Features.Import.Domain;

public enum ImportLoadMode
{
    // Full replace swaps a staging table so a failed or cancelled load never leaves a half-dropped target.
    Replace = 0,

    Append = 1,

    Upsert = 2,

    // Stage validated, replayable GeoJSON and atomically claim a fresh target.
    // Other formats require complete reader diagnostics before they can support this mode.
    CreateValidated = 3,

    // Loads like a replace but refuses a target that already exists, so a repeated upload never
    // silently changes a dataset; appending or replacing has to be asked for.
    CreateOnly = 4,
}

public static class ImportLoadModeRules
{
    // These modes load a staging table and swap it in whole, so the live table never holds a partial load.
    public static bool SwapsInWholeTable(this ImportLoadMode mode)
        => mode is ImportLoadMode.Replace or ImportLoadMode.CreateOnly or ImportLoadMode.CreateValidated;

    public static bool RefusesExistingTarget(this ImportLoadMode mode)
        => mode is ImportLoadMode.CreateOnly or ImportLoadMode.CreateValidated;
}

public sealed class ImportCommitScope
{
    public required object Transaction { get; init; }

    public required string Schema { get; init; }

    public required string PhysicalTable { get; init; }

    // Holds the new rows while the target still serves the earlier ones; null once they are in PhysicalTable.
    public string? StagingTable { get; init; }

    public string RowsTable => StagingTable ?? PhysicalTable;

    public required int FeatureCount { get; init; }

    // The import swaps out the rows of a table that already existed.
    public bool ReplacesExistingTable { get; init; }
}

public delegate ValueTask ImportCommitParticipant(ImportCommitScope scope, CancellationToken cancellationToken);

public sealed record ImportRequest
{
    public string? OperationInstanceId { get; init; }

    // The tenant that owns the resulting job; administrators of other tenants cannot see or control it.
    public string? TenantId { get; init; }

    // The correlation identity is canonical and is never derived from job metadata.
    public string? CorrelationId { get; init; }

    public string? AuditId { get; init; }

    public string? ProposalId { get; init; }

    public Stream? FileStream { get; init; }

    public string? CloudFileId { get; init; }

    public string? LocalFilePath { get; init; }

    public string? ObjectStoreUri { get; init; }

    public string? ObjectStoreETag { get; init; }

    public string? ObjectStoreConnectionId { get; init; }

    public string? ObjectStoreContentType { get; init; }

    public required string FileName { get; init; }

    public string SourceKind { get; init; } = "file";

    public string? SourceUrl { get; init; }

    public string? UploadId { get; init; }

    public required string TableName { get; init; }

    public string? TargetSchema { get; init; }

    // The service the caller publishes this table to once it is imported. The import is refused while another
    // service publishes the table. Null when the caller only loads rows.
    public string? PublishingServiceName { get; init; }

    public int? SourceSrid { get; init; }

    // Feature layer to import from a multi-layer source (GeoPackage table name).
    public string? SourceLayer { get; init; }

    public int? DatumTransformationWkid { get; init; }

    public string? DatumTransformationName { get; init; }

    public double? CoordinateEpoch { get; init; }

    public int? TargetSrid { get; init; }

    public ImportLoadMode LoadMode { get; init; } = ImportLoadMode.CreateOnly;

    // The Dataset's key field. A request may name it to set it; a request that names none uses the stored one.
    public IReadOnlyList<string> KeyColumns { get; init; } = [];

    public CsvImportOptions? CsvOptions { get; init; }

    // A direct append into a table the importer does not own is refused when a commit participant is set, because those batches commit on their own.
    public ImportCommitParticipant? CommitParticipant { get; init; }

    // Checks the new rows of a replacement while readers still have the earlier ones. The import otherwise checks only
    // what the layers already published from the table need.
    public ImportCommitParticipant? ReplacementAdmission { get; init; }

    // Identifies the saved import report; background jobs use their job id so the job status can link to it.
    public string? ReportId { get; init; }

    // The same for every attempt at one append: an attempt whose rows are already committed does not add them again.
    // Null when nothing repeats the import on its own, so each request adds its rows.
    public string? AppendOnceId { get; init; }

    public string? RequestedBy { get; init; }

    // The credential the requester signed in with, so import audit records match the request-level ones.
    public AuditActorType? RequestedByType { get; init; }

    // The requester as a person reads it (display name) and as the identity provider issued it (subject).
    public string? RequestedByName { get; init; }

    public string? RequestedBySubject { get; init; }

    // The person whose approval let an agent's request run; the agent stays the requester.
    public string? ApprovedBy { get; init; }

    public ImportReportRecorder? RowRecorder { get; init; }

    public void Validate()
    {
        ValidateDatumSelection();

        var cloudFileId = string.IsNullOrWhiteSpace(CloudFileId) ? null : CloudFileId;
        var localFilePath = string.IsNullOrWhiteSpace(LocalFilePath) ? null : LocalFilePath;
        var objectStoreUri = string.IsNullOrWhiteSpace(ObjectStoreUri) ? null : ObjectStoreUri;
        var sourceCount = 0;

        if (FileStream != null)
        {
            sourceCount++;
        }

        if (cloudFileId != null)
        {
            sourceCount++;
        }

        if (localFilePath != null)
        {
            sourceCount++;
        }

        if (objectStoreUri != null)
        {
            sourceCount++;
        }

        if (sourceCount == 0)
        {
            throw new InvalidOperationException("Either FileStream, CloudFileId, LocalFilePath, or ObjectStoreUri must be provided.");
        }

        if (sourceCount > 1)
        {
            throw new InvalidOperationException("Only one of FileStream, CloudFileId, LocalFilePath, or ObjectStoreUri should be provided, not multiple sources.");
        }

        ValidateKeyColumns();
    }

    private void ValidateKeyColumns()
    {
        if (KeyColumns.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("The key field name cannot be empty.");
        }

        if (KeyColumns.Any(static key => key.Contains(',', StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The key field name cannot contain a comma.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (KeyColumns.Any(key => !seen.Add(key)))
        {
            throw new InvalidOperationException("The key field list cannot repeat a column.");
        }
    }

    private void ValidateDatumSelection()
    {
        if (DatumTransformationWkid is not null && !string.IsNullOrWhiteSpace(DatumTransformationName))
        {
            throw new InvalidOperationException("Select datumTransformation by WKID or name, using one selector.");
        }

        if (DatumTransformationWkid is <= 0)
        {
            throw new InvalidOperationException("datumTransformation must be a positive WKID.");
        }

        if (CoordinateEpoch is { } epoch && !double.IsFinite(epoch))
        {
            throw new InvalidOperationException("coordinateEpoch must be a finite decimal year.");
        }

    }

    public bool UsesCloudStorage => !string.IsNullOrWhiteSpace(CloudFileId);

    public bool UsesLocalFile => !string.IsNullOrWhiteSpace(LocalFilePath);

    public bool UsesObjectStore => !string.IsNullOrWhiteSpace(ObjectStoreUri);
}
