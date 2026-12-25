// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

// Counts the positions of a geometry from its JSON tokens, so a geometry over the vertex limit is refused before
// its document and coordinates are built.
internal sealed partial class StreamingGeoJsonReader
{
    private static readonly JsonReaderOptions _lenientJson = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    private string? VertexLimitReason(long vertices)
        => vertices > _limits.MaxVertices
            ? string.Create(CultureInfo.InvariantCulture, $"Geometry vertex count ({vertices:N0}) exceeds maximum allowed ({_limits.MaxVertices:N0}).")
            : null;

    // Counts the entry, and records the limit it is over, if any.
    private bool IsWithinLimits(ValidationState validation, long positions)
    {
        if (_limits.MaxFeaturesPerFile > 0 && validation.FeatureCount >= _limits.MaxFeaturesPerFile)
        {
            validation.ExceedsFeatureLimit = true;
            return false;
        }

        validation.FeatureCount++;
        if (VertexLimitReason(positions) is not { } reason)
        {
            return true;
        }

        validation.Add(
            [ImportValidationIssue.Create(ImportValidationErrorCodes.GeometryInvalid, reason, validation.FeatureCount - 1, "geometry")],
            MaxValidationIssues);
        return false;
    }

    private static long CountPositions(ReadOnlySpan<byte> json, GeoJsonRootShape shape)
    {
        var reader = new Utf8JsonReader(json, _lenientJson);
        return reader.Read() ? new PositionCounter(reader, shape).CountToEnd() ?? 0 : 0;
    }

    private ref struct PositionCounter(Utf8JsonReader reader, GeoJsonRootShape shape)
    {
        private readonly GeoJsonRootShape _shape = shape;
        private Utf8JsonReader _reader = reader;
        private bool _inGeometry = shape == GeoJsonRootShape.Geometry;
        private bool _inCoordinates;
        private bool _atArrayStart;
        private long _positions;

        public readonly Utf8JsonReader Reader => _reader;

        // Reads the value the reader is on to its end; null when the buffered data ends first.
        public long? CountToEnd()
        {
            if (_reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
            {
                return 0;
            }

            var rootDepth = _reader.CurrentDepth;
            while (_reader.Read())
            {
                if (_reader.CurrentDepth == rootDepth)
                {
                    return _positions;
                }

                AddToken(_reader.CurrentDepth - rootDepth);
            }

            return null;
        }

        private void AddToken(int depth)
        {
            if (_reader.TokenType == JsonTokenType.PropertyName)
            {
                if (depth == 1 && _shape == GeoJsonRootShape.Feature)
                {
                    _inGeometry = _reader.ValueTextEquals("geometry");
                }

                _inCoordinates = _inGeometry && _reader.ValueTextEquals("coordinates");
            }
            else if (_inCoordinates && _atArrayStart && _reader.TokenType == JsonTokenType.Number)
            {
                _positions++;
            }

            _atArrayStart = _reader.TokenType == JsonTokenType.StartArray;
        }
    }
}
