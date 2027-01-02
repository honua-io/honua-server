// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalOutputGridGuard
{
    private sealed class MosaicGridAccumulator(int extraOutputBands = 0)
    {
        private bool _hasBounds;
        private bool _hasScale;
        private bool _hasGeoreferencedWithoutEpsg;
        private bool _requiresProbe;
        private string? _probeReason;
        private int? _targetEpsg;
        private double _unionMinX = double.PositiveInfinity;
        private double _unionMinY = double.PositiveInfinity;
        private double _unionMaxX = double.NegativeInfinity;
        private double _unionMaxY = double.NegativeInfinity;
        private double _maxExtentX;
        private double _maxExtentY;
        private double _minScaleX = double.PositiveInfinity;
        private double _minScaleY = double.PositiveInfinity;

        public long MaxBytesPerPixel { get; private set; }

        public string? RejectionError { get; private set; }

        public void Include(ReadOnlySpan<byte> source)
        {
            if (RejectionError is not null
                || !GdalRasterDimensionGuard.TryReadRasterDimensions(source, out var dims))
            {
                return;
            }

            MaxBytesPerPixel = Math.Max(MaxBytesPerPixel, ComputeOutputBytesPerPixel(dims, extraOutputBands));
            var bounds = GdalGeoTiffBoundsReader.ReadBounds(source, dims);
            if (bounds is not null)
            {
                IncludeGeoreferencedSource(bounds, dims);
                return;
            }

            if (GdalGeoTiffBoundsReader.HasGeoreferencingTags(source))
            {
                _requiresProbe = true;
                _probeReason ??= "mosaic tile georeferencing could not be derived analytically; VRT output-grid probe required";
            }

            GdalRasterDimensionGuard.ReadGeoTiffPixelScale(source, out var sx, out var sy);
            _hasScale = true;
            _minScaleX = Math.Min(_minScaleX, sx);
            _minScaleY = Math.Min(_minScaleY, sy);
            _maxExtentX = Math.Max(_maxExtentX, dims.Width * sx);
            _maxExtentY = Math.Max(_maxExtentY, dims.Height * sy);
        }

        public GridAdmissionDecision Evaluate(GdalWorkerOptions options)
        {
            if (RejectionError is not null)
            {
                return GridAdmissionDecision.Rejected(RejectionError);
            }

            if (MaxBytesPerPixel <= 0L)
            {
                return GridAdmissionDecision.Admitted;
            }

            GridAdmissionDecision decision;
            if (_hasBounds)
            {
                decision = EvaluateResolution(
                    new GridResolutionRequest
                    {
                        ExtentX = _unionMaxX - _unionMinX,
                        ExtentY = _unionMaxY - _unionMinY,
                        CellSizeX = _minScaleX,
                        CellSizeY = _minScaleY,
                        BytesPerPixel = MaxBytesPerPixel,
                    },
                    options);
            }
            else if (_hasScale)
            {
                decision = EvaluateResolution(
                    new GridResolutionRequest
                    {
                        ExtentX = _maxExtentX,
                        ExtentY = _maxExtentY,
                        CellSizeX = _minScaleX,
                        CellSizeY = _minScaleY,
                        BytesPerPixel = MaxBytesPerPixel,
                    },
                    options);
            }
            else
            {
                decision = GridAdmissionDecision.Admitted;
            }

            if (!decision.IsAdmitted)
            {
                return decision;
            }

            return _requiresProbe
                ? GridAdmissionDecision.NeedsProbe(_probeReason ?? "mosaic output grid requires VRT verification")
                : GridAdmissionDecision.Admitted;
        }

        private void IncludeGeoreferencedSource(
            GeoTiffBounds bounds,
            GdalRasterDimensionGuard.RasterDimensions dims)
        {
            var normalizedSource = NormalizeEpsg(bounds.EpsgCode);
            if (!normalizedSource.HasValue)
            {
                if (_targetEpsg.HasValue)
                {
                    _requiresProbe = true;
                    _probeReason ??= "mosaic combines tiles with and without declared EPSG codes; VRT output-grid probe required";
                }

                _hasGeoreferencedWithoutEpsg = true;
                UnionBounds(bounds);
                return;
            }

            if (!_targetEpsg.HasValue)
            {
                _targetEpsg = normalizedSource;
                if (_hasGeoreferencedWithoutEpsg)
                {
                    _requiresProbe = true;
                    _probeReason ??= "mosaic combines tiles with and without declared EPSG codes; VRT output-grid probe required";
                }

                UnionBounds(bounds);
                return;
            }

            if (normalizedSource.Value == _targetEpsg.Value)
            {
                UnionBounds(bounds);
                return;
            }

            var transformed = TransformBounds(new CrsTransformRequest
            {
                SourceBounds = bounds,
                Dimensions = dims,
                SourceEpsg = normalizedSource.Value,
                TargetEpsg = _targetEpsg.Value,
            });
            if (transformed.Error is not null)
            {
                RejectionError = transformed.Error;
                return;
            }

            if (transformed.Bounds is not null)
            {
                UnionBounds(transformed.Bounds);
                return;
            }

            _requiresProbe = true;
            _probeReason ??= $"mosaic CRS pair EPSG:{normalizedSource.Value.ToString(CultureInfo.InvariantCulture)} -> EPSG:{_targetEpsg.Value.ToString(CultureInfo.InvariantCulture)} cannot be analytically bounded; VRT output-grid probe required";
        }

        private void UnionBounds(GeoTiffBounds bounds)
        {
            _hasBounds = true;
            _unionMinX = Math.Min(_unionMinX, bounds.MinX);
            _unionMinY = Math.Min(_unionMinY, bounds.MinY);
            _unionMaxX = Math.Max(_unionMaxX, bounds.MaxX);
            _unionMaxY = Math.Max(_unionMaxY, bounds.MaxY);
            _minScaleX = Math.Min(_minScaleX, bounds.ScaleX);
            _minScaleY = Math.Min(_minScaleY, bounds.ScaleY);
        }
    }

    public static GridAdmissionDecision EvaluateMosaic(
        IReadOnlyList<byte[]> sources,
        GdalWorkerOptions options,
        int extraOutputBands = 0)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(options);

        var accumulator = new MosaicGridAccumulator(extraOutputBands);
        for (var i = 0; i < sources.Count; i++)
        {
            accumulator.Include(sources[i]);
        }

        return accumulator.Evaluate(options);
    }
}
