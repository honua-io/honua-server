// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// Row-level outcomes for the saved import report. Reasons are fixed, client-safe sentences: database
// error text never reaches the report, only the category it maps to and the column it names.
internal sealed partial class StreamingFileImportService
{
    private const string FeatureIdAttribute = "id";

    private readonly record struct GateIssue(string Category, string Action, string Reason)
    {
        public static GateIssue Rejected(string category, string reason) => new(category, ImportRowActions.Rejected, reason);

        public static readonly GateIssue Repaired = new(
            ImportRowCategories.RepairedGeometry,
            ImportRowActions.Repaired,
            "The geometry was invalid (for example a self-intersecting polygon) and was repaired before it was stored.");
    }

    private static class GateReasons
    {
        public const string NonFiniteCoordinates = "The geometry has coordinates that are not numbers (NaN or infinity).";
        public const string InvalidTopology = "The geometry is invalid (self-intersection, ring orientation or hole placement).";
        public const string Unrepairable = "The geometry is invalid and could not be repaired into a valid shape.";
        public const string TooLarge = "The geometry exceeds the import size limits.";
        public const string OutsideTargetRange = "The geometry lies entirely outside the range the target coordinate system can represent.";
    }

    // A row whose write failed was already recorded as rejected, so its geometry repair is not reported.
    private static async ValueTask RecordGateOutcomesAsync(ImportBatchWriteRequest batch, CancellationToken cancellationToken)
    {
        if (batch.RowRecorder is null)
        {
            return;
        }

        var results = batch.GeometryResults;
        for (var index = 0; index < results.Length; index++)
        {
            if (!results[index].IsValueCreated || batch.UnwrittenRows.Contains(index))
            {
                continue;
            }

            var result = results[index].Value;
            if (result.SplitAtAntimeridian && !result.Skipped)
            {
                batch.RowRecorder.RecordInformationalCategory(ImportRowCategories.AntimeridianSplit);
            }

            if (result.Issue is { } issue)
            {
                var row = new SourceRow(batch.Features[index], batch.SourceRows[index]);
                await batch.RowRecorder.RecordAsync(row.Describe(issue, batch.RowRecorder), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static ValueTask RecordWriteFailureAsync(ImportBatchWriteRequest batch, int index, Exception exception)
    {
        if (batch.RowRecorder is null)
        {
            return ValueTask.CompletedTask;
        }

        batch.UnwrittenRows.Add(index);
        var row = new SourceRow(batch.Features[index], batch.SourceRows[index]);
        var issue = row.Describe(ClassifyWriteFailure(exception), batch.RowRecorder) with
        {
            Field = (exception as PostgresException)?.ColumnName,
        };
        return batch.RowRecorder.RecordAsync(issue, CancellationToken.None);
    }

    private static GateIssue ClassifyWriteFailure(Exception exception) => exception switch
    {
        PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } => GateIssue.Rejected(
            ImportRowCategories.DuplicateKey, "Another row already uses this key value."),
        PostgresException { SqlState: PostgresErrorCodes.NotNullViolation } => GateIssue.Rejected(
            ImportRowCategories.MissingRequired, "A required value is missing."),
        PostgresException { SqlState: "22P02" or "22003" or "22007" or "22008" or "42804" } => GateIssue.Rejected(
            ImportRowCategories.TypeMismatch, "A value does not match the type of its column."),
        PostgresException postgres when IsCoordinateRangeFailure(postgres) => GateIssue.Rejected(
            ImportRowCategories.CoordinateOutOfRange, "The coordinates are outside the valid range of the coordinate system."),
        _ => GateIssue.Rejected(ImportRowCategories.WriteFailed, "The row could not be stored."),
    };

    private static bool IsCoordinateRangeFailure(PostgresException exception)
        => exception.MessageText.Contains("out of range", StringComparison.OrdinalIgnoreCase)
            || exception.MessageText.Contains("invalid coordinate", StringComparison.OrdinalIgnoreCase);

    // Rows the reader could not read never reach a batch. A WKT record that could not be parsed has no reason to list, only a count.
    private static async ValueTask ReportReaderRowsAsync(
        ImportReportRecorder? recorder,
        (int Readable, UnreadableSourceFeatures Unreadable, int UnparseableRecords) rows,
        CancellationToken cancellationToken)
    {
        if (recorder is null)
        {
            return;
        }

        await rows.Unreadable.RecordAsync(recorder, cancellationToken);
        if (rows.UnparseableRecords > 0)
        {
            recorder.RecordUnlisted(ImportRowCategories.UnreadableRow, rows.UnparseableRecords);
        }

        recorder.RecordRowsRead(rows.Readable + rows.Unreadable.Count + rows.UnparseableRecords);
    }

    private readonly record struct SourceRow(IFeature Feature, int Number)
    {
        private const int Wgs84 = 4326;
        private const int MaxFeatureIdLength = 256;

        public ImportRowIssue Describe(GateIssue issue, ImportReportRecorder recorder)
        {
            var rejected = issue.Action == ImportRowActions.Rejected;
            var keepSource = rejected && issue.Category != ImportRowCategories.GeometryTooLarge && recorder.KeepsRowSource;
            var source = keepSource ? CaptureSource() : default;
            return new ImportRowIssue
            {
                SourceRow = Number,
                FeatureId = FeatureId(),
                Category = issue.Category,
                Action = issue.Action,
                Reason = issue.Reason,
                SourcePropertiesJson = source.Properties,
                SourceGeometryWkt = source.Geometry,
                SourceOmitted = rejected && source is (null, null),
            };
        }

        // Source capture is best effort: a row whose data cannot be written out is still reported, without it.
        private (string? Properties, string? Geometry) CaptureSource()
        {
            try
            {
                return (BuildPropertiesJson(Feature), Feature.Geometry is { } geometry ? GeometryText(geometry) : null);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return default;
            }
        }

        // Geometry outside WGS84 keeps its SRID (EWKT), so the download never presents it as longitude and latitude.
        private static string GeometryText(NetTopologySuite.Geometries.Geometry geometry)
        {
            var wkt = new WKTWriter(4).Write(geometry);
            return geometry.SRID is > 0 and not Wgs84
                ? string.Create(CultureInfo.InvariantCulture, $"SRID={geometry.SRID};{wkt}")
                : wkt;
        }

        private string? FeatureId()
            => Feature.Attributes is { } attributes && attributes.Exists(FeatureIdAttribute)
                && Convert.ToString(attributes[FeatureIdAttribute], CultureInfo.InvariantCulture) is { } id
                ? id[..Math.Min(id.Length, MaxFeatureIdLength)]
                : null;
    }
}
