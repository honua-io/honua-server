// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private sealed record RowScreenSource(ImportRequest Request, SupportedFileFormat Format, int SourceSrid)
    {
        public required ImportLimits Limits { get; init; }

        // Source rows skipped before the screen sees a feature (unparseable WKT records, unreadable features)
        // still occupy rows of the file.
        public Func<int>? SkippedRows { get; init; }

        public CoordinateScan? UndeclaredScan { get; init; }

        // Published names of the columns that keep a row's raw geometry value when it cannot be read.
        public Func<IEnumerable<string>>? UnreadableGeometryColumns { get; init; }
    }

    private readonly record struct RowRejection(GateIssue Issue, string? Field);

    // Rejects rows that cannot be stored as written before any of them reaches a batch: coordinates outside the
    // range of their geographic coordinate system, a WKT/EWKT value whose own SRID contradicts the declared source,
    // values that do not parse as the type the first rows gave their column, and rows the reader marked rejected.
    // The first rows are held until that type is decided, then released in file order. Each rejected row is listed
    // in the import report.
    private sealed class SourceRowScreen(RowScreenSource source, ImportTypedColumnInference inference)
    {
        private const int SampleRows = 1_000;

        // About 6.7 million vertices.
        private const long MaxSampleBytes = 256 * 1024 * 1024;
        private const double MaxLongitude = 180;

        // Lines and polygons that cross the antimeridian may continue past ±180; they are cut there when stored.
        private const double MaxAntimeridianLongitude = 360;

        private readonly bool _checksEmbeddedSrid = source.Request.SourceSrid.HasValue
            && source.Format is SupportedFileFormat.Csv or SupportedFileFormat.Wkt;
        private readonly HeldFeatureBudget _heldBudget = new(MaxSampleBytes);
        private List<(IFeature Feature, int Row)>? _held = [];
        private int? _fileSrid;

        public int Rejected { get; private set; }

        // The source row of the feature Screen yielded last.
        public int ReleasedRow { get; private set; }

        public async IAsyncEnumerable<IFeature> Screen(
            IAsyncEnumerable<IFeature> features,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var read = 0;
            await foreach (var feature in features.WithCancellation(cancellationToken))
            {
                var row = ++read + (source.SkippedRows?.Invoke() ?? 0);
                foreach (var (held, heldRow) in Hold(feature, row))
                {
                    if (await PassesAsync(held, heldRow, cancellationToken))
                    {
                        ReleasedRow = heldRow;
                        yield return held;
                    }
                }
            }

            foreach (var (held, heldRow) in Release())
            {
                if (await PassesAsync(held, heldRow, cancellationToken))
                {
                    ReleasedRow = heldRow;
                    yield return held;
                }
            }
        }

        private List<(IFeature Feature, int Row)> Hold(IFeature feature, int row)
        {
            if (_held is null)
            {
                return [(feature, row)];
            }

            if (CoordinateRejection(feature) is null)
            {
                foreach (var name in feature.Attributes?.GetNames() ?? [])
                {
                    inference.Sample(name, feature.Attributes![name], row);
                }
            }

            _held.Add((feature, row));
            _heldBudget.Add(feature);
            return _held.Count < SampleRows && !_heldBudget.IsSpent ? [] : Release();
        }

        private List<(IFeature Feature, int Row)> Release()
        {
            if (_held is not { } held)
            {
                return [];
            }

            _held = null;
            inference.KeepUnreadableGeometryAsText(source.UnreadableGeometryColumns?.Invoke() ?? []);
            inference.DecideSample();
            return held;
        }

        private async ValueTask<bool> PassesAsync(IFeature feature, int row, CancellationToken cancellationToken)
        {
            if ((SourceRejection(feature) ?? CoordinateRejection(feature) ?? ValueRejection(feature)) is not { } rejection)
            {
                return true;
            }

            Rejected++;
            if (source.Request.RowRecorder is { } recorder)
            {
                var issue = new SourceRow(feature, row).Describe(rejection.Issue, recorder) with { Field = rejection.Field };
                await recorder.RecordAsync(issue, cancellationToken).ConfigureAwait(false);
            }

            if (!source.Limits.ContinueOnError)
            {
                if (rejection.Issue.Category == ImportRowCategories.CoordinateOutOfRange
                    && source.UndeclaredScan is { } scan
                    && DecideUndeclaredCrs(scan) is { Srid: null, RefusalMessage: { } refusal })
                {
                    throw new ImportSridValidationException(SourceSridRequiredIssues(refusal));
                }

                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Row {row}: {rejection.Issue.Reason}"));
            }

            return false;
        }

        private static RowRejection? SourceRejection(IFeature feature)
            => feature is RejectedSourceRow rejected
                ? new RowRejection(GateIssue.Rejected(rejected.Category, rejected.Reason), null)
                : null;

        private RowRejection? CoordinateRejection(IFeature feature)
        {
            if (feature.Geometry is not { } geometry)
            {
                return null;
            }

            if (ContradictsEmbeddedSrid(geometry.SRID))
            {
                return Refuse(ImportRowCategories.InvalidGeometry,
                    $"The value declares SRID={geometry.SRID}, but the import's source coordinate system is EPSG:{source.SourceSrid}.");
            }

            if (geometry.IsEmpty)
            {
                return null;
            }

            var srid = ShouldApplyDetectedSourceSrid(source.Format, source.Request.SourceSrid, geometry.SRID) ? source.SourceSrid : geometry.SRID;
            if (!GeographicSridClassifier.IsGeographicSrid(srid))
            {
                return null;
            }

            var envelope = geometry.EnvelopeInternal;
            var longitudeLimit = geometry is Point ? MaxLongitude : MaxAntimeridianLongitude;
            if (envelope.MinX < -longitudeLimit || envelope.MaxX > longitudeLimit || envelope.Width > 2 * MaxLongitude)
            {
                return Refuse(ImportRowCategories.CoordinateOutOfRange,
                    $"Longitude {(envelope.MinX < -longitudeLimit ? envelope.MinX : envelope.MaxX)} is outside -180 to 180, the range of EPSG:{srid}.");
            }

            return envelope.MinY < -90 || envelope.MaxY > 90
                ? Refuse(ImportRowCategories.CoordinateOutOfRange,
                    $"Latitude {(envelope.MinY < -90 ? envelope.MinY : envelope.MaxY)} is outside -90 to 90, the range of EPSG:{srid}.")
                : null;
        }

        // A declared sourceSrid overrides one SRID the whole file carries; a row naming a third SRID contradicts both.
        private bool ContradictsEmbeddedSrid(int srid)
        {
            if (!_checksEmbeddedSrid || srid <= 0)
            {
                return false;
            }

            _fileSrid ??= srid;
            return srid != _fileSrid && srid != source.SourceSrid;
        }

        private RowRejection? ValueRejection(IFeature feature)
        {
            var names = feature.Attributes?.GetNames() ?? [];
            for (var index = 0; index < names.Length; index++)
            {
                if (inference.Mismatch(names[index], feature.Attributes![names[index]]) is { } reason)
                {
                    return new RowRejection(GateIssue.Rejected(ImportRowCategories.TypeMismatch, reason), names[index]);
                }
            }

            return null;
        }

        private static RowRejection Refuse(string category, FormattableString reason)
            => new(GateIssue.Rejected(category, FormattableString.Invariant(reason)), null);
    }
}
