// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private static readonly CompositeFormat _fittedToWebMercatorWarningFormat =
        CompositeFormat.Parse("{0} feature(s) reached beyond the Web Mercator range and were fitted to it: parts beyond ±180° longitude were split at the antimeridian and moved into range, and parts beyond ±85.0511° latitude were clipped off.");
    private static readonly CompositeFormat _outsideWebMercatorWarningFormat =
        CompositeFormat.Parse("{0} feature(s) lie entirely beyond ±85.0511° latitude, which Web Mercator cannot represent, and were not imported.");

    private sealed class GeometryRepairTally
    {
        public int Repaired { get; set; }

        public int SkippedInvalid { get; set; }

        public int FittedToWebMercator { get; private set; }

        public int OutsideWebMercator { get; private set; }

        public int Failed => SkippedInvalid + OutsideWebMercator;

        public GeometryRepairTally Copy() => (GeometryRepairTally)MemberwiseClone();

        public void Restore(GeometryRepairTally earlier)
        {
            Repaired = earlier.Repaired;
            SkippedInvalid = earlier.SkippedInvalid;
            FittedToWebMercator = earlier.FittedToWebMercator;
            OutsideWebMercator = earlier.OutsideWebMercator;
        }

        // The geometry fitted to the target projection's range, or null when nothing of it can be represented.
        public NtsGeometry? FitToTargetRange(NtsGeometry geometry, int targetSrid)
        {
            if (!WebMercatorRange.Applies(geometry.SRID, targetSrid))
            {
                return geometry;
            }

            var fitted = WebMercatorRange.Fit(geometry);
            if (fitted.IsEmpty)
            {
                return null;
            }

            FittedToWebMercator += ReferenceEquals(fitted, geometry) ? 0 : 1;
            return fitted;
        }

        public void CountOutsideTargetRange() => OutsideWebMercator++;

        public IEnumerable<string> Warnings()
        {
            (int Count, CompositeFormat Format)[] warnings =
            [
                (Repaired, _repairedGeometryWarningFormat),
                (SkippedInvalid, _skippedInvalidGeometryWarningFormat),
                (FittedToWebMercator, _fittedToWebMercatorWarningFormat),
                (OutsideWebMercator, _outsideWebMercatorWarningFormat)
            ];
            return warnings.Where(warning => warning.Count > 0).Select(warning => string.Format(null, warning.Format, warning.Count));
        }
    }
}
