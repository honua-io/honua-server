// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Memory;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services;

internal sealed record JsonProcessingState
{
    public bool InFeaturesArray { get; init; }
    public bool AwaitingFeaturesArray { get; init; }
    public int FeatureDepth { get; init; }
    public bool IsCollectingFeature { get; init; }
    public int FeatureStartIndex { get; init; } = -1;
    public ArrayBufferWriter<byte>? FeatureBuffer { get; init; }
    public bool IsComplete { get; init; }
    public bool AwaitingRootType { get; init; }
    public GeoJsonRootShape? SingleObjectShape { get; init; }
}

internal sealed record GeoJsonValidationResult(int FeatureCount, IReadOnlyList<ImportValidationIssue> Issues)
{
    public string? RootShapeWarning { get; init; }

    // Warning-severity issues (e.g. a geometry that will be repaired on import) are advisory and
    // must not fail the file; only Error-severity issues make the document invalid.
    public bool IsValid => !Issues.Any(issue => issue.Severity == ImportValidationSeverity.Error);
}

internal sealed partial class StreamingGeoJsonReader
{
    private readonly ImportLimits _limits;
    private readonly GeometryFactory _geometryFactory;
    private const int MaxValidationIssues = 100;
    private static readonly HashSet<string> _knownGeometryTypes = new(StringComparer.Ordinal)
    {
        "Point",
        "MultiPoint",
        "LineString",
        "MultiLineString",
        "Polygon",
        "MultiPolygon",
        "GeometryCollection"
    };

    public StreamingGeoJsonReader(ImportLimits? limits = null)
    {
        _limits = limits ?? ImportLimits.Default;
        _geometryFactory = new GeometryFactory(new PrecisionModel(), 4326);
    }

    public async IAsyncEnumerable<IFeature> ReadFeaturesAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var start = stream.CanSeek ? stream.Position : 0;
        GeoJsonRootShape? singleObjectShape = null;
        var buffer = MemoryPool.RentByteArray(_limits.StreamBufferSize);
        byte[]? leftoverBuffer = null;
        byte[]? combinedBuffer = null;
        var leftoverLength = 0;
        try
        {
            var jsonReaderState = new JsonReaderState(new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var featureCount = 0;
            var processingState = new JsonProcessingState();
            var firstChunk = true;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // An unfinished token is scanned again from its start, so each read at least doubles the data held.
                var readSize = NextReadSize(leftoverLength);
                buffer = GrowBuffer(buffer, readSize);
                var minimumRead = Math.Clamp(leftoverLength, 1, readSize);
                var bytesRead = await stream.ReadAtLeastAsync(
                    buffer.AsMemory(0, readSize), minimumRead, throwOnEndOfStream: false, cancellationToken);
                var isFinalBlock = bytesRead < minimumRead;
                // Combine leftover with new data
                ReadOnlyMemory<byte> data;
                if (leftoverLength == 0)
                {
                    data = buffer.AsMemory(0, bytesRead);
                }
                else
                {
                    combinedBuffer = MemoryPool.RentByteArray(leftoverLength + bytesRead);
                    leftoverBuffer!.AsSpan(0, leftoverLength).CopyTo(combinedBuffer);
                    buffer.AsSpan(0, bytesRead).CopyTo(combinedBuffer.AsSpan(leftoverLength, bytesRead));
                    data = combinedBuffer.AsMemory(0, leftoverLength + bytesRead);
                }

                // Skip a leading UTF-8 BOM (EF BB BF) on the first chunk — many real-world
                // GeoJSON files (and anything written via Encoding.UTF8) start with one, and
                // Utf8JsonReader treats it as an invalid start-of-value token otherwise.
                if (firstChunk)
                {
                    // A stream may return fewer than the three bytes needed to recognize a BOM.
                    if (data.Length < 3 && !isFinalBlock)
                    {
                        leftoverBuffer ??= MemoryPool.RentByteArray(3);
                        data.Span.CopyTo(leftoverBuffer);
                        leftoverLength = data.Length;
                        if (combinedBuffer != null)
                        {
                            MemoryPool.ReturnByteArray(combinedBuffer, clearArray: false);
                            combinedBuffer = null;
                        }
                        continue;
                    }
                    firstChunk = false;
                    var span = data.Span;
                    if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                    {
                        data = data[3..];
                    }
                }

                // Process chunk synchronously to avoid ref struct issues
                var (features, newState, newProcessingState, consumed) = ProcessJsonChunk(
                    data, new Utf8JsonReader(data.Span, isFinalBlock, jsonReaderState), processingState);

                jsonReaderState = newState;
                processingState = newProcessingState;

                // Yield all features found in this chunk
                foreach (var feature in features)
                {
                    yield return UnreadableSourceFeature.AtIndex(feature, featureCount++);

                    // Check feature limit
                    if (_limits.MaxFeaturesPerFile > 0 && featureCount >= _limits.MaxFeaturesPerFile)
                    {
                        break;
                    }
                }

                var remaining = data.Length - consumed;
                if (_limits.MaxSingleFeatureBytes > 0 && remaining > _limits.MaxSingleFeatureBytes)
                {
                    // A single un-closed feature (or pre-feature leftover) has grown past the
                    // per-feature memory budget. Fail fast instead of buffering the whole file
                    // in RAM, which a few crafted concurrent uploads could otherwise use to OOM
                    // the host.
                    throw new InvalidDataException(
                        $"A single GeoJSON feature (or unparsed leftover) exceeds the maximum " +
                        $"in-memory size of {_limits.MaxSingleFeatureBytes:N0} bytes. The feature " +
                        "object is too large to stream; split the input or raise " +
                        "ImportLimits.MaxSingleFeatureBytes.");
                }

                if (remaining > 0)
                {
                    if (leftoverBuffer == null || leftoverBuffer.Length < remaining)
                    {
                        if (leftoverBuffer != null)
                        {
                            MemoryPool.ReturnByteArray(leftoverBuffer, clearArray: false);
                        }

                        leftoverBuffer = MemoryPool.RentByteArray(remaining);
                    }

                    data.Span.Slice(consumed, remaining).CopyTo(leftoverBuffer);
                    leftoverLength = remaining;
                }
                else
                {
                    if (leftoverBuffer != null)
                    {
                        MemoryPool.ReturnByteArray(leftoverBuffer, clearArray: false);
                        leftoverBuffer = null;
                    }

                    leftoverLength = 0;
                }

                if (combinedBuffer != null)
                {
                    MemoryPool.ReturnByteArray(combinedBuffer, clearArray: false);
                    combinedBuffer = null;
                }

                if (_limits.MaxFeaturesPerFile > 0 && featureCount >= _limits.MaxFeaturesPerFile)
                {
                    break;
                }

                if (processingState.IsComplete || isFinalBlock)
                {
                    singleObjectShape = processingState.SingleObjectShape;
                    break;
                }
            }
        }
        finally
        {
            MemoryPool.ReturnByteArray(buffer);
            if (combinedBuffer != null)
            {
                MemoryPool.ReturnByteArray(combinedBuffer, clearArray: false);
            }

            if (leftoverBuffer != null)
            {
                MemoryPool.ReturnByteArray(leftoverBuffer, clearArray: false);
            }
        }

        if (singleObjectShape is { } shape)
        {
            yield return UnreadableSourceFeature.AtIndex(await ReadSingleObjectAsync(stream, new(start, shape), cancellationToken), 0);
        }
    }

    private static byte[] GrowBuffer(byte[] buffer, int capacity)
    {
        if (buffer.Length >= capacity)
        {
            return buffer;
        }

        var larger = MemoryPool.RentByteArray(capacity);
        MemoryPool.ReturnByteArray(buffer);
        return larger;
    }

    private int NextReadSize(int leftoverLength)
    {
        if (_limits.MaxSingleFeatureBytes <= 0)
        {
            return Math.Max(_limits.StreamBufferSize, leftoverLength);
        }

        var remainingFeatureBytes = Math.Max(0, _limits.MaxSingleFeatureBytes - leftoverLength);
        return (int)Math.Max(_limits.StreamBufferSize, Math.Min(leftoverLength, remainingFeatureBytes + 1));
    }

    public async Task<GeoJsonValidationResult> ValidateAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var validation = new ValidationState();
        byte[]? buffer = null;
        try
        {
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }

            // Retain only an incomplete token or feature to avoid source-sized arrays in the shared pool.
            var maxCapacity = _limits.MaxSingleFeatureBytes > 0
                ? (int)Math.Min(_limits.MaxSingleFeatureBytes, Array.MaxLength)
                : Array.MaxLength;
            var capacity = Math.Min(_limits.StreamBufferSize, maxCapacity);
            buffer = MemoryPool.RentByteArray(capacity);
            var buffered = 0;
            var firstChunk = true;
            var state = new JsonReaderState(new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            while (true)
            {
                if (buffered == capacity)
                {
                    if (capacity == maxCapacity)
                    {
                        throw new InvalidDataException("A single GeoJSON feature or token exceeds the preflight memory budget.");
                    }
                    capacity = (int)Math.Min((long)capacity * 2, maxCapacity);
                    var larger = MemoryPool.RentByteArray(capacity);
                    buffer.AsSpan(0, buffered).CopyTo(larger);
                    MemoryPool.ReturnByteArray(buffer);
                    buffer = larger;
                }
                var read = await stream.ReadAtLeastAsync(
                    buffer.AsMemory(buffered, capacity - buffered), capacity - buffered, throwOnEndOfStream: false, cancellationToken);
                buffered += read;
                if (firstChunk)
                {
                    if (buffered < 3 && read > 0) continue;
                    firstChunk = false;
                    if (buffered >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                    {
                        buffer.AsSpan(3, buffered - 3).CopyTo(buffer);
                        buffered -= 3;
                    }
                }
                var consumed = ValidateChunk(buffer.AsSpan(0, buffered), read == 0, ref state, validation);
                buffer.AsSpan(consumed, buffered - consumed).CopyTo(buffer);
                buffered -= consumed;
                if (_limits.MaxSingleFeatureBytes > 0 && buffered > _limits.MaxSingleFeatureBytes)
                {
                    throw new InvalidDataException("A single GeoJSON feature or token exceeds the preflight memory budget.");
                }
                if (read == 0) break;
            }

            if (IsSingleObject(validation.RootShape) && !validation.SawFeaturesArray && stream.CanSeek)
            {
                stream.Position = 0;
                using var document = await ParseSingleObjectAsync(stream, validation.RootShape, cancellationToken);
                return ValidateSingleObject(document, validation.RootShape);
            }

            AddDocumentStructureIssues(validation);
            if (validation.ExceedsFeatureLimit)
            {
                validation.Issues.Add(ImportValidationIssue.Create(
                    ImportValidationErrorCodes.FeatureLimitExceeded, FeatureLimitMessage(_limits.MaxFeaturesPerFile), field: "features"));
            }
        }
        catch (JsonException)
        {
            validation.Issues.Add(ImportValidationIssue.Create(
                ImportValidationErrorCodes.InvalidGeoJson,
                "GeoJSON document is not valid JSON."));
        }
        finally
        {
            if (buffer != null) MemoryPool.ReturnByteArray(buffer);
            if (stream.CanSeek) stream.Position = 0;
        }
        return new GeoJsonValidationResult(validation.FeatureCount, validation.Issues)
        {
            RootShapeWarning = validation.IsFeatureArray ? RootShapeWarning(GeoJsonRootShape.FeatureArray) : null
        };
    }

    internal static string FeatureLimitMessage(int maxFeatures)
        => string.Create(CultureInfo.InvariantCulture,
            $"The file holds more than {maxFeatures} features, the most this server imports from one file. Split the file, or ask the server's operator to raise the limit.");

    private sealed class ValidationState
    {
        private int _warningCount;

        public List<ImportValidationIssue> Issues { get; } = [];

        public int ErrorCount { get; private set; }

        // Errors and warnings are capped separately so advisory warnings (null or repaired geometries, possibly
        // one per feature) can never crowd out an error later in the file.
        public void Add(IEnumerable<ImportValidationIssue> issues, int cap)
        {
            foreach (var issue in issues)
            {
                var isError = issue.Severity == ImportValidationSeverity.Error;
                if ((isError ? ErrorCount : _warningCount) >= cap)
                    continue;
                Issues.Add(issue);
                if (isError)
                    ErrorCount++;
                else
                    _warningCount++;
            }
        }
        public int FeatureCount { get; set; }
        public bool ExceedsFeatureLimit { get; set; }
        public bool IsFeatureCollection { get; set; }
        public bool IsFeatureArray { get; set; }
        public bool HasNonObjectEntry { get; set; }
        public bool SawFeaturesArray { get; set; }
        public GeoJsonRootShape RootShape { get; set; } = GeoJsonRootShape.Unrecognized;
        public int FeatureDepth { get; set; } = 2;
        public bool HasFeaturesArray { get; set; }
        public bool InFeaturesArray { get; set; }
        public string? RootProperty { get; set; }
    }

    private int ValidateChunk(ReadOnlySpan<byte> data, bool finalBlock,
        ref JsonReaderState state, ValidationState validation)
    {
        var reader = new Utf8JsonReader(data, finalBlock, state);
        while (true)
        {
            var before = reader;
            if (!reader.Read()) break;
            if (reader.CurrentDepth == 0 && reader.TokenType == JsonTokenType.StartArray)
            {
                validation.IsFeatureArray = true;
                validation.HasFeaturesArray = true;
                validation.InFeaturesArray = true;
                validation.FeatureDepth = 1;
            }
            else if (validation.InFeaturesArray && reader.CurrentDepth == validation.FeatureDepth)
            {
                var entry = new PositionCounter(reader, GeoJsonRootShape.Feature);
                if (entry.CountToEnd() is not { } positions)
                {
                    reader = before;
                    break;
                }

                if (IsWithinLimits(validation, positions))
                {
                    using var feature = JsonDocument.ParseValue(ref reader);
                    ValidateEntry(validation, feature.RootElement);
                }
                else
                {
                    reader = entry.Reader;
                }
            }
            else if (reader.CurrentDepth == 1)
            {
                ReadRootMember(reader, validation);
            }
        }
        state = reader.CurrentState;
        return checked((int)reader.BytesConsumed);
    }

    private void ValidateEntry(ValidationState validation, JsonElement entry)
    {
        validation.HasNonObjectEntry |= entry.ValueKind != JsonValueKind.Object;
        if (validation.ErrorCount < MaxValidationIssues)
        {
            validation.Add(ValidateFeature(entry, validation.FeatureCount - 1), MaxValidationIssues);
        }
    }

    private static void ReadRootMember(Utf8JsonReader reader, ValidationState validation)
    {
        if (reader.TokenType == JsonTokenType.PropertyName)
        {
            validation.RootProperty = reader.GetString();
            return;
        }

        if (validation.RootProperty == "type")
        {
            validation.RootShape = reader.TokenType == JsonTokenType.String
                ? ShapeOfType(reader.GetString())
                : GeoJsonRootShape.Unrecognized;
            validation.IsFeatureCollection = validation.RootShape == GeoJsonRootShape.FeatureCollection;
        }
        if (validation.RootProperty == "features")
        {
            validation.HasFeaturesArray = reader.TokenType == JsonTokenType.StartArray;
            validation.SawFeaturesArray |= validation.HasFeaturesArray;
            validation.InFeaturesArray = validation.HasFeaturesArray;
        }
        if (reader.TokenType == JsonTokenType.EndArray) validation.InFeaturesArray = false;
        validation.RootProperty = null;
    }

    // The streaming reader reads only objects as features and stops at the first features array, so either case
    // refuses the file rather than one row.
    private static void AddDocumentStructureIssues(ValidationState validation)
    {
        if (validation.HasNonObjectEntry)
        {
            validation.Issues.Add(ImportValidationIssue.Create(
                ImportValidationErrorCodes.InvalidGeoJson,
                "Every entry of the GeoJSON features array must be a Feature object.", field: "features"));
        }
        if (IsSingleObject(validation.RootShape) && validation.SawFeaturesArray)
        {
            validation.Issues.Add(ImportValidationIssue.Create(
                ImportValidationErrorCodes.InvalidGeoJson,
                "A GeoJSON Feature or geometry cannot also hold a features array.", field: "features"));
        }
        if (!validation.IsFeatureCollection && !validation.IsFeatureArray)
        {
            validation.Issues.Add(ImportValidationIssue.Create(
                ImportValidationErrorCodes.InvalidGeoJson,
                "GeoJSON root object must have type \"FeatureCollection\".", field: "type"));
        }
        if (!validation.HasFeaturesArray || validation.FeatureCount == 0)
        {
            validation.Issues.Add(ImportValidationIssue.Create(
                ImportValidationErrorCodes.EmptyDataset,
                validation.HasFeaturesArray
                    ? "GeoJSON FeatureCollection does not contain any features."
                    : "GeoJSON FeatureCollection does not contain a features array.", field: "features"));
        }
    }

    private (List<IFeature> features, JsonReaderState newState, JsonProcessingState newProcessingState, int consumed) ProcessJsonChunk(
        ReadOnlyMemory<byte> data,
        Utf8JsonReader reader,
        JsonProcessingState processingState)
    {
        var features = new List<IFeature>();
        var lastConsumed = 0;

        var inFeaturesArray = processingState.InFeaturesArray;
        var awaitingFeaturesArray = processingState.AwaitingFeaturesArray;
        var featureDepth = processingState.FeatureDepth;
        var isCollectingFeature = processingState.IsCollectingFeature;
        var featureStartIndex = processingState.FeatureStartIndex;
        var featureBuffer = processingState.FeatureBuffer;
        var isComplete = processingState.IsComplete;
        var awaitingRootType = processingState.AwaitingRootType;
        var singleObjectShape = processingState.SingleObjectShape;
        var featureBufferOffset = 0;

        void BufferFeatureBytes(int endExclusive)
        {
            if (featureBuffer == null || endExclusive <= featureBufferOffset)
            {
                return;
            }

            featureBuffer.Write(data.Span.Slice(featureBufferOffset, endExclusive - featureBufferOffset));
            featureBufferOffset = endExclusive;
        }

        while (!isComplete)
        {
            if (!reader.Read())
            {
                break;
            }

            lastConsumed = (int)reader.BytesConsumed;

            if (awaitingFeaturesArray)
            {
                // Preserve this state when the property name and opening array arrive in different reads.
                awaitingFeaturesArray = false;
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    inFeaturesArray = true;
                    featureDepth = reader.CurrentDepth;
                }
            }
            else if (awaitingRootType)
            {
                // A single Feature or bare geometry is read whole once the stream is rewound.
                awaitingRootType = false;
                var rootShape = reader.TokenType == JsonTokenType.String ? ShapeOfType(reader.GetString()) : GeoJsonRootShape.Unrecognized;
                if (IsSingleObject(rootShape))
                {
                    singleObjectShape = rootShape;
                    isComplete = true;
                    break;
                }
            }
            else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1
                && reader.GetString() == "features" && !inFeaturesArray)
            {
                awaitingFeaturesArray = true;
            }
            else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1
                && !inFeaturesArray && reader.ValueTextEquals("type"))
            {
                awaitingRootType = true;
            }
            else if (reader.TokenType == JsonTokenType.StartArray && reader.CurrentDepth == 0)
            {
                inFeaturesArray = true;
                featureDepth = 0;
            }
            else if (inFeaturesArray)
            {
                if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == featureDepth + 1)
                {
                    // Start of a feature
                    isCollectingFeature = true;
                    featureStartIndex = (int)reader.TokenStartIndex;
                }
                else if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == featureDepth + 1)
                {
                    // End of a feature - parse it
                    if (isCollectingFeature)
                    {
                        var featureEnd = (int)reader.BytesConsumed;
                        IFeature feature;
                        if (featureBuffer != null)
                        {
                            BufferFeatureBytes(featureEnd);
                            feature = ParseFeature(featureBuffer.WrittenMemory);
                        }
                        else
                        {
                            var featureMemory = data.Slice(featureStartIndex, featureEnd - featureStartIndex);
                            feature = ParseFeature(featureMemory);
                        }

                        features.Add(feature);

                        isCollectingFeature = false;
                        featureStartIndex = -1;
                        featureBuffer = null;
                        featureBufferOffset = 0;
                    }
                }
                else if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == featureDepth)
                {
                    // End of features array
                    isComplete = true;
                    break;
                }
            }
        }

        if (isCollectingFeature)
        {
            if (featureBuffer == null && featureStartIndex >= 0 && featureStartIndex < data.Length)
            {
                featureBuffer = new ArrayBufferWriter<byte>(Math.Max(1, lastConsumed - featureStartIndex));
                // Only retain consumed tokens here. The incomplete token suffix is already
                // carried by leftoverBuffer; copying it twice corrupts every spanning feature.
                featureBuffer.Write(data.Span.Slice(featureStartIndex, lastConsumed - featureStartIndex));
            }
            else
            {
                BufferFeatureBytes(lastConsumed);
            }

            // A single feature object that spans many chunks accumulates here across
            // ProcessJsonChunk calls. Cap its in-memory size so one pathologically large
            // (or never-closing) feature cannot buffer the whole file in RAM.
            if (_limits.MaxSingleFeatureBytes > 0 &&
                featureBuffer != null &&
                featureBuffer.WrittenCount > _limits.MaxSingleFeatureBytes)
            {
                throw new InvalidDataException(
                    $"A single GeoJSON feature exceeds the maximum in-memory size of " +
                    $"{_limits.MaxSingleFeatureBytes:N0} bytes. The feature object is too large " +
                    "to stream; split the input or raise ImportLimits.MaxSingleFeatureBytes.");
            }
        }

        var newProcessingState = new JsonProcessingState
        {
            InFeaturesArray = inFeaturesArray,
            AwaitingFeaturesArray = awaitingFeaturesArray,
            FeatureDepth = featureDepth,
            IsCollectingFeature = isCollectingFeature,
            FeatureStartIndex = featureStartIndex,
            FeatureBuffer = featureBuffer,
            IsComplete = isComplete,
            AwaitingRootType = awaitingRootType,
            SingleObjectShape = singleObjectShape
        };

        return (features, reader.CurrentState, newProcessingState, lastConsumed);
    }

    // A feature the import cannot store fails only its own row; the reader's loop stamps its position.
    private IFeature ParseFeature(ReadOnlyMemory<byte> featureJson)
    {
        try
        {
            if (VertexLimitReason(CountPositions(featureJson.Span, GeoJsonRootShape.Feature)) is { } reason)
            {
                return UnreadableSourceFeature.Unplaced(reason);
            }

            using var document = JsonDocument.Parse(featureJson);
            return ToFeature(document.RootElement);
        }
        catch (JsonException)
        {
            return UnreadableSourceFeature.Unplaced("the feature is not valid JSON");
        }
        catch (InvalidOperationException)
        {
            return UnreadableSourceFeature.Unplaced("the feature contains invalid JSON text");
        }
    }

    private IFeature ToFeature(JsonElement root)
    {
        var check = CheckFeature(root, featureIndex: null);
        if (check.Error is { } error)
        {
            return UnreadableSourceFeature.Unplaced(error.Message);
        }

        var attributes = new AttributesTable();
        if (root.TryGetProperty("properties", out var propertiesElement) &&
            propertiesElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in propertiesElement.EnumerateObject())
            {
                var value = GetPropertyValue(prop.Value);
                if (attributes.Exists(prop.Name))
                {
                    attributes[prop.Name] = value;
                }
                else
                {
                    attributes.Add(prop.Name, value);
                }
            }
        }

        if (root.TryGetProperty("id", out var idElement) && GetPropertyValue(idElement) is { } featureId)
        {
            if (attributes.GetNames().Any(static name => name.Equals("id", StringComparison.OrdinalIgnoreCase)))
            {
                var propertyIdName = MovePropertyIds(attributes);
                attributes.Add("id", featureId);
                return new GeoJsonPropertyIdFeature(check.Geometry, attributes, propertyIdName);
            }

            attributes.Add("id", featureId);
        }

        return new Feature(check.Geometry, attributes);
    }

    // The top-level id is the feature identifier, so every 'properties.id' (any case) moves to the next free
    // 'property_id' name; the first name used is returned for the import report.
    private static string MovePropertyIds(AttributesTable attributes)
    {
        string? first = null;
        foreach (var idName in attributes.GetNames().Where(static name => name.Equals("id", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            var name = GeoJsonPropertyIdFeature.PropertyIdName;
            for (var suffix = 2; attributes.Exists(name); suffix++)
            {
                name = GeoJsonPropertyIdFeature.PropertyIdName + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            }

            var value = attributes[idName];
            attributes.DeleteAttribute(idName);
            attributes.Add(name, value);
            first ??= name;
        }

        return first!;
    }

    private NtsGeometry? ParseGeometry(JsonElement geometryElement)
    {
        if (geometryElement.ValueKind == JsonValueKind.Null)
            return null;

        if (!geometryElement.TryGetProperty("type", out var typeElement))
            return null;

        var geometryType = typeElement.GetString();
        if (string.IsNullOrEmpty(geometryType))
            return null;

        if (!geometryElement.TryGetProperty("coordinates", out var coordsElement))
        {
            // Handle GeometryCollection
            if (geometryType == "GeometryCollection" &&
                geometryElement.TryGetProperty("geometries", out var geometriesElement))
            {
                var geometries = geometriesElement.EnumerateArray()
                    .Select(ParseGeometry)
                    .Where(geom => geom != null)
                    .Select(geom => geom!)
                    .ToArray();
                return _geometryFactory.CreateGeometryCollection(geometries);
            }
            return null;
        }

        // Broad catch is intentional: coordsElement is untrusted GeoJSON input, and the various
        // Parse* helpers can throw a mix of format/index/topology exceptions for malformed
        // coordinate arrays. Returning null here surfaces as a clean, reported validation issue
        // at the call site ("geometry coordinates are invalid or incomplete") rather than
        // aborting the whole import stream.
        try
        {
            return geometryType switch
            {
                "Point" => ParsePoint(coordsElement),
                "MultiPoint" => ParseMultiPoint(coordsElement),
                "LineString" => ParseLineString(coordsElement),
                "MultiLineString" => ParseMultiLineString(coordsElement),
                "Polygon" => ParsePolygon(coordsElement),
                "MultiPolygon" => ParseMultiPolygon(coordsElement),
                _ => null
            };
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            return null;
        }
    }

    private string? ValidateParsedGeometry(NtsGeometry geometry)
    {
        if (geometry.IsEmpty)
        {
            return "GeoJSON geometry is empty.";
        }

        if (VertexLimitReason(geometry.NumPoints) is { } vertexLimitReason)
        {
            return vertexLimitReason;
        }

        var ringCount = CountRings(geometry);
        if (ringCount > _limits.MaxRings)
        {
            return $"Geometry ring count ({ringCount:N0}) exceeds maximum allowed ({_limits.MaxRings:N0}).";
        }

        if (!ValidateCoordinates(geometry))
        {
            return "Geometry contains invalid coordinates (NaN or Infinity).";
        }

        // Topology validity (self-intersection, ring orientation, hole placement) is intentionally
        // NOT rejected here: failing the whole-file preflight on an invalid ring would be
        // inconsistent with every other import reader and with the edit paths' shared repair
        // pipeline. The shared per-row validity gate at insertion time (CreateWkb /
        // ImportLimits.GeometryValidityMode) repairs (default), rejects, or accepts invalid
        // geometry per config — so a single bad ring does not discard the entire file.
        return null;
    }

    private static int CountRings(NtsGeometry geometry)
    {
        return geometry switch
        {
            Polygon polygon => 1 + polygon.NumInteriorRings,
            MultiPolygon multiPolygon => multiPolygon.Geometries
                .OfType<Polygon>()
                .Sum(p => 1 + p.NumInteriorRings),
            GeometryCollection collection => collection.Geometries.Sum(CountRings),
            _ => 0
        };
    }

    private static bool ValidateCoordinates(NtsGeometry geometry)
    {
        foreach (var coord in geometry.Coordinates)
        {
            if (double.IsNaN(coord.X) || double.IsInfinity(coord.X) ||
                double.IsNaN(coord.Y) || double.IsInfinity(coord.Y))
            {
                return false;
            }

            if (!double.IsNaN(coord.Z) && double.IsInfinity(coord.Z))
            {
                return false;
            }
        }

        return true;
    }

    private Point ParsePoint(JsonElement coords)
    {
        var coordinate = ParseCoordinate(coords);
        return _geometryFactory.CreatePoint(coordinate);
    }

    private MultiPoint ParseMultiPoint(JsonElement coords)
    {
        var points = coords.EnumerateArray()
            .Select(pointCoords => _geometryFactory.CreatePoint(ParseCoordinate(pointCoords)))
            .ToArray();
        return _geometryFactory.CreateMultiPoint(points);
    }

    private LineString ParseLineString(JsonElement coords)
    {
        var coordinates = ParseCoordinateArray(coords);
        return _geometryFactory.CreateLineString(coordinates);
    }

    private MultiLineString ParseMultiLineString(JsonElement coords)
    {
        var lineStrings = coords.EnumerateArray()
            .Select(ParseCoordinateArray)
            .Where(coordinates => coordinates.Length >= 2)
            .Select(_geometryFactory.CreateLineString)
            .ToArray();
        return _geometryFactory.CreateMultiLineString(lineStrings);
    }

    private Polygon? ParsePolygon(JsonElement coords)
    {
        // RFC 7946 §3.1.6: the first ring is the exterior ring; any further rings
        // are interior rings (holes).  If the exterior ring is degenerate (< 4
        // positions), reject the whole polygon rather than silently promoting a
        // hole into the shell position.
        LinearRing? shell = null;
        var holes = new List<LinearRing>();
        var ringIndex = 0;

        // Not a simple map/select: this loop folds rings into shell/hole state and can
        // short-circuit with an early return on a degenerate exterior ring, so an
        // imperative loop is clearer than a LINQ chain here.
        foreach (var coordinates in (coords.EnumerateArray()).Select(ringCoords => ParseCoordinateArray(ringCoords)))
        {
            if (ringIndex == 0)
            {
                if (coordinates.Length < 4)
                {
                    // Degenerate exterior ring — the polygon cannot be constructed.
                    return null;
                }

                shell = _geometryFactory.CreateLinearRing(coordinates);
            }
            else if (coordinates.Length >= 4)
            {
                holes.Add(_geometryFactory.CreateLinearRing(coordinates));
            }
            // Interior rings with < 4 positions are silently skipped (degenerate
            // holes do not affect exterior membership).

            ringIndex++;
        }

        if (shell is null)
            return _geometryFactory.CreatePolygon();

        return _geometryFactory.CreatePolygon(shell, holes.Count > 0 ? holes.ToArray() : null);
    }

    private MultiPolygon ParseMultiPolygon(JsonElement coords)
    {
        var polygons = coords.EnumerateArray()
            .Select(ParsePolygon)
            .Where(polygon => polygon != null)
            .Select(polygon => polygon!)
            .ToArray();
        return _geometryFactory.CreateMultiPolygon(polygons);
    }

    private static Coordinate ParseCoordinate(JsonElement coords)
    {
        var enumerator = coords.EnumerateArray();
        if (!enumerator.MoveNext())
        {
            throw new FormatException("Coordinate must contain at least two values.");
        }

        var x = enumerator.Current.GetDouble();
        if (!enumerator.MoveNext())
        {
            throw new FormatException("Coordinate must contain at least two values.");
        }

        var y = enumerator.Current.GetDouble();
        if (enumerator.MoveNext())
        {
            var z = enumerator.Current.GetDouble();
            return new CoordinateZ(x, y, z);
        }

        return new Coordinate(x, y);
    }

    private static Coordinate[] ParseCoordinateArray(JsonElement coords)
    {
        // Pre-allocate array to avoid List growth and ToArray() allocation
        var coordCount = coords.GetArrayLength();
        var coordinates = new Coordinate[coordCount];

        var index = 0;
        foreach (var coord in coords.EnumerateArray())
        {
            coordinates[index++] = ParseCoordinate(coord);
        }
        return coordinates;
    }

    // A number that does not survive a double, such as a 20-digit ID, a 19-digit decimal or a value beyond the
    // double range, keeps its exact text, so two distinct values never become equal.
    private static object GetNonIntegerNumber(JsonElement element)
    {
        var text = element.GetRawText();
        return element.TryGetDouble(out var number) && ExactNumberText.SurvivesDouble(text, number) ? number : text;
    }

    private static object? GetPropertyValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            // Box the integer before the conditional can promote it to double and
            // round values beyond 2^53. This path also handles top-level feature IDs.
            JsonValueKind.Number => element.TryGetInt64(out var longVal) ? (object)longVal : GetNonIntegerNumber(element),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Array => element.Clone(),
            JsonValueKind.Object => element.Clone(),
            _ => null
        };
    }

}
