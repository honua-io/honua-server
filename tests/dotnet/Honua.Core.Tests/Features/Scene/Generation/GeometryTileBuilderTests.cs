// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Scene.Generation;

public sealed class GeometryTileBuilderTests
{
    [UnitTest]
    public void BuildGlb_ProducesGlbHeaderAndTwoChunks()
    {
        var glb = BuildSimpleSquare();

        // 12-byte GLB header: magic + version + length.
        BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(0, 4)).Should().Be(0x46546C67); // "glTF"
        BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(4, 4)).Should().Be(2u);
        BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(8, 4)).Should().Be((uint)glb.Length);

        // First chunk header at offset 12 must be JSON.
        BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(16, 4)).Should().Be(0x4E4F534Au);
    }

    [UnitTest]
    public void BuildGlb_IsByteIdenticalAcrossRuns()
    {
        var glb1 = BuildSimpleSquare();
        var glb2 = BuildSimpleSquare();

        glb1.Should().Equal(glb2);
    }

    [UnitTest]
    public void BuildGlb_PreservesAttributesInStructuralMetadata()
    {
        var glb = BuildSimpleSquare();
        var json = ExtractJsonChunk(glb);

        using var doc = JsonDocument.Parse(json);
        var ext = doc.RootElement.GetProperty("extensions").GetProperty("EXT_structural_metadata");
        var classProps = ext.GetProperty("schema").GetProperty("classes")
            .GetProperty("honua_feature_class").GetProperty("properties");

        classProps.TryGetProperty("name", out _).Should().BeTrue();
        classProps.TryGetProperty("height", out _).Should().BeTrue();
    }

    [UnitTest]
    public void BuildGlb_EmitsFeatureIdAttributeAndPropertyTable()
    {
        var glb = BuildSimpleSquare();
        var json = ExtractJsonChunk(glb);

        using var doc = JsonDocument.Parse(json);
        var primitive = doc.RootElement.GetProperty("meshes")[0]
            .GetProperty("primitives")[0];

        primitive.GetProperty("attributes").TryGetProperty("_FEATURE_ID_0", out _).Should().BeTrue();
        var ext = primitive.GetProperty("extensions").GetProperty("EXT_mesh_features");
        var featureIds = ext.GetProperty("featureIds")[0];
        featureIds.GetProperty("featureCount").GetInt32().Should().Be(2);
        featureIds.GetProperty("propertyTable").GetInt32().Should().Be(0);
    }

    [UnitTest]
    public void BuildGlb_RecentersPositionsAboutNodeTranslation()
    {
        // Subtract the per-tile ECEF centroid, emitted as the node translation, before
        // casting positions to float32. Absolute ECEF coordinates near 6.3e6 meters
        // would quantize vertices to roughly 0.5–1 meter.
        var glb = BuildSimpleSquare();
        var json = ExtractJsonChunk(glb);

        using var doc = JsonDocument.Parse(json);

        // The single node must now carry a double[3] translation (the RTC center)
        // that is near the surface of the Earth in ECEF (|centroid| ~ 6.37e6 m).
        var node = doc.RootElement.GetProperty("nodes")[0];
        node.GetProperty("mesh").GetInt32().Should().Be(0);
        var translation = node.GetProperty("translation").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        translation.Should().HaveCount(3);
        var translationMagnitude = Math.Sqrt(
            translation[0] * translation[0]
            + translation[1] * translation[1]
            + translation[2] * translation[2]);
        translationMagnitude.Should().BeApproximately(6_371_000d, 50_000d,
            "the node translation is the tile's absolute ECEF centroid near the ellipsoid surface.");

        // The POSITION accessor min/max must now be small-magnitude (the recentered
        // extents of a ~0.1 deg square are well under ~20 km, not millions of meters).
        var posAccessor = doc.RootElement.GetProperty("accessors")[0];
        var min = posAccessor.GetProperty("min").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        var max = posAccessor.GetProperty("max").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        foreach (var component in min.Concat(max))
        {
            Math.Abs(component).Should().BeLessThan(50_000d,
                "recentered POSITION extents must be small-magnitude so float32 retains sub-centimeter precision.");
        }

        // Spot-check a raw stored POSITION float: it must be small-magnitude
        // (i.e. relative to the RTC center), not absolute ECEF (~6.3e6).
        var posView = posAccessor.GetProperty("bufferView").GetInt32();
        var bufferViews = doc.RootElement.GetProperty("bufferViews");
        var posByteOffset = bufferViews[posView].GetProperty("byteOffset").GetInt32();
        var bin = ExtractBinChunk(glb);
        var firstX = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(posByteOffset, 4));
        Math.Abs(firstX).Should().BeLessThan(50_000f,
            "stored POSITION floats are relative to the node translation, not absolute ECEF.");
    }

    [UnitTest]
    public void BuildGlb_Recentering_PreservesSubMeterPrecision()
    {
        // Two vertices 0.1 m apart on the same building wall must remain
        // distinguishable after the float cast. With absolute ECEF in float32 the
        // ~0.5-1 m quantization step would collapse them onto the same value;
        // recentering keeps them distinct.
        var lower = new SceneVertex(-122.41999990, 37.77000000, 100.00);
        var near = new SceneVertex(-122.41999990, 37.77000000, 100.10); // +0.10 m in height
        var line = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.LineString,
                Vertices = new[] { lower, near }
            }
        };

        var glb = GeometryTileBuilder.BuildGlb(
            [line],
            metadataAttributes: Array.Empty<SceneAttributeSchema>(),
            extrusion: null);
        var json = ExtractJsonChunk(glb);
        using var doc = JsonDocument.Parse(json);

        var posAccessor = doc.RootElement.GetProperty("accessors")[0];
        var posView = posAccessor.GetProperty("bufferView").GetInt32();
        var posByteOffset = doc.RootElement.GetProperty("bufferViews")[posView]
            .GetProperty("byteOffset").GetInt32();
        var bin = ExtractBinChunk(glb);

        // Two vertices => 6 floats. Their per-axis difference magnitude should sum
        // to ~0.1 m and must be non-zero (i.e. the two vertices did not collapse).
        var v0 = new float[3];
        var v1 = new float[3];
        for (var i = 0; i < 3; i++)
        {
            v0[i] = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(posByteOffset + i * 4, 4));
            v1[i] = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(posByteOffset + 12 + i * 4, 4));
        }
        var dist = Math.Sqrt(
            Math.Pow(v0[0] - v1[0], 2) + Math.Pow(v0[1] - v1[1], 2) + Math.Pow(v0[2] - v1[2], 2));
        dist.Should().BeGreaterThan(0.0,
            "a 0.1 m vertex offset must survive the float32 cast after RTC recentering.");
        dist.Should().BeApproximately(0.1, 0.02,
            "the recentered float positions must preserve the 0.1 m offset to within float precision.");
    }

    [UnitTest]
    public void BuildGlb_AppliesExtrusionToProducePositiveZ()
    {
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = SquareRing()
            },
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["height"] = 25.0
            }
        };

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "height", FieldName = "height", SchemaType = "SCALAR", SchemaComponentType = "FLOAT32" }
        };

        var extrusion = new MetadataV2ExtrusionInfo
        {
            HeightField = "height",
            Unit = MetadataV2VerticalUnits.Meters
        };

        var glb = GeometryTileBuilder.BuildGlb([feature], schemas, extrusion);
        glb.Length.Should().BeGreaterThan(0);

        // Sanity: extruded prism should produce more vertices than a flat
        // polygon (top fan + bottom fan + 6 verts per wall).
        var glbFlat = GeometryTileBuilder.BuildGlb(
            [feature with { Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) }],
            schemas,
            extrusion: null);
        glb.Length.Should().BeGreaterThan(glbFlat.Length);
    }

    [UnitTest]
    public void BuildGlb_ExtrusionWithZeroHeight_EmitsOnlyTheFootprintWithoutZeroAreaWalls()
    {
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = SquareRing()
            },
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["height"] = null
            }
        };
        var extrusion = new MetadataV2ExtrusionInfo
        {
            HeightField = "height",
            Unit = MetadataV2VerticalUnits.Meters
        };

        var glb = GeometryTileBuilder.BuildGlb([feature], [], extrusion);

        using var doc = JsonDocument.Parse(ExtractJsonChunk(glb));
        const int footprintFanVertexCount = 6;
        doc.RootElement.GetProperty("accessors")[0].GetProperty("count").GetInt32().Should().Be(footprintFanVertexCount);
    }

    [UnitTest]
    public void BuildGlb_RejectsHeterogeneousGeometryTypes()
    {
        var pointFeature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Point,
                Vertices = new[] { new SceneVertex(0, 0, null) }
            }
        };
        var lineFeature = new SceneFeature
        {
            Id = 2,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.LineString,
                Vertices = new[] { new SceneVertex(0, 0, null), new SceneVertex(1, 1, null) }
            }
        };

        var act = () => GeometryTileBuilder.BuildGlb(
            [pointFeature, lineFeature],
            metadataAttributes: Array.Empty<SceneAttributeSchema>(),
            extrusion: null);

        act.Should().Throw<ArgumentException>().WithMessage("*share the same geometry kind*");
    }

    [UnitTest]
    public void BuildGlb_AllNullStringMetadata_EmitsValidNonZeroValuesBufferView()
    {
        // glTF 2.0 requires bufferView.byteLength >= 1, so a STRING column
        // whose values are all null (or all empty) must still emit a values
        // buffer view of at least one byte. The string offsets stay at 0,
        // so every feature still resolves to an empty string of length 0.
        var features = new[]
        {
            new SceneFeature
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Polygon,
                    Vertices = SquareRing()
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = null
                }
            },
            new SceneFeature
            {
                Id = 2,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Polygon,
                    Vertices = SquareRing(offsetLon: 0.001)
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = string.Empty
                }
            }
        };

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "name", FieldName = "name", SchemaType = "STRING", SchemaComponentType = string.Empty }
        };

        var glb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null);
        var json = ExtractJsonChunk(glb);

        using var doc = JsonDocument.Parse(json);
        var nameProperty = doc.RootElement.GetProperty("extensions").GetProperty("EXT_structural_metadata")
            .GetProperty("propertyTables")[0]
            .GetProperty("properties").GetProperty("name");
        var valuesView = nameProperty.GetProperty("values").GetInt32();
        var stringOffsetsView = nameProperty.GetProperty("stringOffsets").GetInt32();

        var bufferViews = doc.RootElement.GetProperty("bufferViews");
        var valuesByteLength = bufferViews[valuesView].GetProperty("byteLength").GetInt32();
        var offsetsByteLength = bufferViews[stringOffsetsView].GetProperty("byteLength").GetInt32();

        valuesByteLength.Should().BeGreaterThanOrEqualTo(1,
            "glTF 2.0 forbids zero-length bufferViews; an all-null STRING column must pad its values view to at least one byte.");
        offsetsByteLength.Should().Be((features.Length + 1) * 4,
            "string offsets remain (count+1)*4 bytes regardless of value content; every offset is 0 for empty strings.");

        // Verify every offset is 0 — readers slicing the values buffer with
        // those offsets get zero-length spans (correct empty strings).
        var binPayload = ExtractBinChunk(glb);
        var offsetsByteOffset = bufferViews[stringOffsetsView].GetProperty("byteOffset").GetInt32();
        for (var i = 0; i <= features.Length; i++)
        {
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(
                binPayload.AsSpan(offsetsByteOffset + i * 4, 4));
            offset.Should().Be(0u,
                "all-null/all-empty string offsets stay at 0 so every value decodes as empty string.");
        }
    }

    [UnitTest]
    public void BuildGlb_StringMetadataFromNumericValue_IsCultureInvariant()
    {
        // Numeric values routed to a STRING column use invariant formatting so the GLB
        // stays byte-identical across locales: 1234.5 must remain "1234.5" under de-DE.
        var features = new[]
        {
            new SceneFeature
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Polygon,
                    Vertices = SquareRing()
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["label"] = 1234.5d
                }
            }
        };

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "label", FieldName = "label", SchemaType = "STRING", SchemaComponentType = string.Empty }
        };

        var originalCulture = CultureInfo.CurrentCulture;
        byte[] germanGlb;
        byte[] invariantGlb;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            germanGlb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null);

            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            invariantGlb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        // Byte-identical regardless of the thread culture.
        germanGlb.Should().Equal(invariantGlb,
            "STRING metadata must format with the invariant culture so the GLB is byte-stable across locales.");

        // And the encoded string is the invariant "1234.5", not the de-DE "1234,5".
        var json = ExtractJsonChunk(germanGlb);
        using var doc = JsonDocument.Parse(json);
        var labelProperty = doc.RootElement.GetProperty("extensions").GetProperty("EXT_structural_metadata")
            .GetProperty("propertyTables")[0]
            .GetProperty("properties").GetProperty("label");
        var valuesView = labelProperty.GetProperty("values").GetInt32();
        var bufferViews = doc.RootElement.GetProperty("bufferViews");
        var valuesByteOffset = bufferViews[valuesView].GetProperty("byteOffset").GetInt32();
        var valuesByteLength = bufferViews[valuesView].GetProperty("byteLength").GetInt32();

        var bin = ExtractBinChunk(germanGlb);
        var encoded = Encoding.UTF8.GetString(bin, valuesByteOffset, valuesByteLength);
        encoded.Should().Be("1234.5",
            "the numeric STRING value must be invariant-formatted, not locale-formatted (\"1234,5\").");
    }

    [UnitTest]
    public void BuildGlb_PreservesInt64AttributesBeyondInt32Range()
    {
        var beyondMax = (long)int.MaxValue + 100L;
        var beyondMin = (long)int.MinValue - 100L;

        var features = new[]
        {
            new SceneFeature
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Polygon,
                    Vertices = SquareRing()
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["big_id"] = beyondMax
                }
            },
            new SceneFeature
            {
                Id = 2,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Polygon,
                    Vertices = SquareRing(offsetLon: 0.001)
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["big_id"] = beyondMin
                }
            }
        };

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "big_id", FieldName = "big_id", SchemaType = "SCALAR", SchemaComponentType = "INT64" }
        };

        var glb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null);
        var json = ExtractJsonChunk(glb);

        using var doc = JsonDocument.Parse(json);
        var classProps = doc.RootElement.GetProperty("extensions").GetProperty("EXT_structural_metadata")
            .GetProperty("schema").GetProperty("classes")
            .GetProperty("honua_feature_class").GetProperty("properties");
        classProps.GetProperty("big_id").GetProperty("componentType").GetString().Should().Be("INT64");

        var bigIdView = doc.RootElement.GetProperty("extensions").GetProperty("EXT_structural_metadata")
            .GetProperty("propertyTables")[0]
            .GetProperty("properties").GetProperty("big_id")
            .GetProperty("values").GetInt32();

        var bufferView = doc.RootElement.GetProperty("bufferViews")[bigIdView];
        var byteOffset = bufferView.GetProperty("byteOffset").GetInt32();
        var byteLength = bufferView.GetProperty("byteLength").GetInt32();
        (byteOffset % 8).Should().Be(0, "INT64 buffer views must be 8-byte aligned per EXT_structural_metadata");
        byteLength.Should().Be(features.Length * 8);

        var binPayload = ExtractBinChunk(glb);
        BinaryPrimitives.ReadInt64LittleEndian(binPayload.AsSpan(byteOffset, 8)).Should().Be(beyondMax);
        BinaryPrimitives.ReadInt64LittleEndian(binPayload.AsSpan(byteOffset + 8, 8)).Should().Be(beyondMin);
    }

    [UnitTest]
    public void BuildGlb_Int64Column_FractionalDoubleEmitsCoercionWarning()
    {
        // Fractional values are non-integral and must emit the coercion warning,
        // including an in-range double such as 12.5.
        var features = NumericFeaturePair(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["big_id"] = 12.5 },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["big_id"] = 99.75 });

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "big_id", FieldName = "big_id", SchemaType = "SCALAR", SchemaComponentType = "INT64" }
        };
        var warnings = new List<string>();

        var glb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null, warnings: warnings);

        warnings.Should().ContainSingle(w => w.Contains("big_id", StringComparison.Ordinal)
            && w.Contains("coerced", StringComparison.Ordinal)
            && w.Contains("INT64", StringComparison.Ordinal),
            "fractional doubles on an INT64 metadata column must surface the documented non-integral coercion warning.");

        var (byteOffset, _) = GetInt64BufferRange(glb, "big_id");
        var binPayload = ExtractBinChunk(glb);
        // Math.Truncate(12.5) = 12; Math.Truncate(99.75) = 99
        BinaryPrimitives.ReadInt64LittleEndian(binPayload.AsSpan(byteOffset, 8)).Should().Be(12L);
        BinaryPrimitives.ReadInt64LittleEndian(binPayload.AsSpan(byteOffset + 8, 8)).Should().Be(99L);
    }

    [UnitTest]
    public void BuildGlb_Int64Column_DecimalMaxValueClampsWithoutThrowing()
    {
        // Casting decimal.MaxValue to long is checked in C# and throws
        // OverflowException; report it as a non-fatal coercion warning.
        var features = NumericFeaturePair(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["big_id"] = decimal.MaxValue },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["big_id"] = decimal.MinValue });

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "big_id", FieldName = "big_id", SchemaType = "SCALAR", SchemaComponentType = "INT64" }
        };
        var warnings = new List<string>();

        Action act = () => GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null, warnings: warnings);
        act.Should().NotThrow<OverflowException>();

        var glb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null, warnings: warnings);
        var (byteOffset, _) = GetInt64BufferRange(glb, "big_id");
        var binPayload = ExtractBinChunk(glb);
        BinaryPrimitives.ReadInt64LittleEndian(binPayload.AsSpan(byteOffset, 8)).Should().Be(long.MaxValue);
        BinaryPrimitives.ReadInt64LittleEndian(binPayload.AsSpan(byteOffset + 8, 8)).Should().Be(long.MinValue);

        warnings.Should().Contain(w => w.Contains("big_id", StringComparison.Ordinal)
            && w.Contains("coerced", StringComparison.Ordinal),
            "out-of-range decimals must surface the non-integral coercion warning instead of throwing.");
    }

    [UnitTest]
    public void BuildGlb_Int64Column_NonFiniteFloatingClampsToZeroWithWarning()
    {
        var features = NumericFeaturePair(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["big_id"] = double.PositiveInfinity },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["big_id"] = double.NaN });

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "big_id", FieldName = "big_id", SchemaType = "SCALAR", SchemaComponentType = "INT64" }
        };
        var warnings = new List<string>();

        var glb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null, warnings: warnings);
        var (byteOffset, _) = GetInt64BufferRange(glb, "big_id");
        var binPayload = ExtractBinChunk(glb);
        BinaryPrimitives.ReadInt64LittleEndian(binPayload.AsSpan(byteOffset, 8)).Should().Be(0L,
            "non-finite values have no defensible Int64 representation; coerce to zero deterministically.");
        BinaryPrimitives.ReadInt64LittleEndian(binPayload.AsSpan(byteOffset + 8, 8)).Should().Be(0L);

        warnings.Should().Contain(w => w.Contains("big_id", StringComparison.Ordinal)
            && w.Contains("coerced", StringComparison.Ordinal));
    }

    [UnitTest]
    public void BuildGlb_Int32Column_OutOfRangeNumericStringClampsWithWarning()
    {
        // Postgres scene feature source projects JSONB attributes through
        // `attributes ->> @field` which always returns TEXT. A native
        // bigint value above Int32.MaxValue therefore reaches the writer
        // as the string "2147483648"; without explicit string-numeric
        // fallback it silently becomes 0 with no clamping warning.
        var features = NumericFeaturePair(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["height"] = "2147483648" },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["height"] = "-2147483649" });

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "height", FieldName = "height", SchemaType = "SCALAR", SchemaComponentType = "INT32" }
        };
        var warnings = new List<string>();

        var glb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null, warnings: warnings);

        var (byteOffset, _) = GetInt32BufferRange(glb, "height");
        var binPayload = ExtractBinChunk(glb);
        BinaryPrimitives.ReadInt32LittleEndian(binPayload.AsSpan(byteOffset, 4)).Should().Be(int.MaxValue,
            "out-of-range positive integer strings must clamp to Int32.MaxValue, not silently flatten to 0.");
        BinaryPrimitives.ReadInt32LittleEndian(binPayload.AsSpan(byteOffset + 4, 4)).Should().Be(int.MinValue,
            "out-of-range negative integer strings must clamp to Int32.MinValue.");

        warnings.Should().Contain(w => w.Contains("height", StringComparison.Ordinal)
            && w.Contains("clamped", StringComparison.Ordinal),
            "out-of-range numeric strings on an INT32 column must surface the documented clamping warning.");
    }

    [UnitTest]
    public void BuildGlb_EmitsDoubleSidedMaterialReferencedByPrimitive()
    {
        // glTF 2.0 §3.6.4: the default material has doubleSided=false, so
        // back-face culling drops triangles whose vertices wind clockwise
        // when viewed from the camera. PostGIS polygon outer rings are
        // typically CCW but not guaranteed; emit a single double-sided
        // default material so any source winding renders both sides in
        // every standards-compliant viewer.
        var glb = BuildSimpleSquare();
        var json = ExtractJsonChunk(glb);

        using var doc = JsonDocument.Parse(json);

        var materials = doc.RootElement.GetProperty("materials");
        materials.GetArrayLength().Should().Be(1);
        materials[0].GetProperty("doubleSided").GetBoolean().Should().BeTrue();

        var primitive = doc.RootElement.GetProperty("meshes")[0]
            .GetProperty("primitives")[0];
        primitive.GetProperty("material").GetInt32().Should().Be(0,
            "every primitive must reference the double-sided material so back-face culling cannot drop CW rings.");
    }

    [UnitTest]
    public void BuildGlb_WithSymbology_BakesPerFeatureColor0Attribute()
    {
        var features = NumericFeaturePair(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = "a" },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = "b" });

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "name", FieldName = "name", SchemaType = "STRING", SchemaComponentType = string.Empty }
        };

        // Colors are authored in sRGB; mid grey 128 is 0.2159 in the linear space glTF vertex colors use.
        var symbology = new[]
        {
            new ResolvedSymbology(new Symbology3DColor(255, 128, 0), 1.0, true),
            new ResolvedSymbology(new Symbology3DColor(0, 1, 255), 0.5, true)
        };

        var glb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null, perFeatureSymbology: symbology);
        var json = ExtractJsonChunk(glb);

        using var doc = JsonDocument.Parse(json);

        // The primitive must reference the COLOR_0 attribute (accessor 2).
        var primitive = doc.RootElement.GetProperty("meshes")[0].GetProperty("primitives")[0];
        primitive.GetProperty("attributes").GetProperty("COLOR_0").GetInt32().Should().Be(2);

        // Sixteen bits per channel keep the dark sRGB tones apart once they are linear.
        var colorAccessor = doc.RootElement.GetProperty("accessors")[2];
        colorAccessor.GetProperty("componentType").GetInt32().Should().Be(5123);
        colorAccessor.GetProperty("normalized").GetBoolean().Should().BeTrue();
        colorAccessor.GetProperty("type").GetString().Should().Be("VEC4");

        // The material switches to PBR with BLEND so vertex alpha is honored.
        var material = doc.RootElement.GetProperty("materials")[0];
        material.GetProperty("alphaMode").GetString().Should().Be("BLEND");
        material.GetProperty("pbrMetallicRoughness").GetProperty("baseColorFactor")
            .EnumerateArray().Select(e => e.GetDouble()).Should().Equal(1.0, 1.0, 1.0, 1.0);

        var colorView = colorAccessor.GetProperty("bufferView").GetInt32();
        var byteOffset = doc.RootElement.GetProperty("bufferViews")[colorView].GetProperty("byteOffset").GetInt32();
        var bin = ExtractBinChunk(glb);
        var lastVertex = colorAccessor.GetProperty("count").GetInt32() - 1;
        ReadColor(bin, byteOffset, vertex: 0).Should().Equal(65535, 14146, 0, 65535);
        ReadColor(bin, byteOffset, lastVertex).Should().Equal(0, 20, 65535, 32768);
    }

    private static int[] ReadColor(byte[] bin, int byteOffset, int vertex)
        => [.. Enumerable.Range(0, 4).Select(channel => (int)BitConverter.ToUInt16(bin, byteOffset + (vertex * 8) + (channel * 2)))];

    [UnitTest]
    public void BuildGlb_WithoutSymbology_OmitsColor0AndKeepsLegacyMaterial()
    {
        var glb = BuildSimpleSquare();
        var json = ExtractJsonChunk(glb);

        using var doc = JsonDocument.Parse(json);
        var primitive = doc.RootElement.GetProperty("meshes")[0].GetProperty("primitives")[0];
        primitive.GetProperty("attributes").TryGetProperty("COLOR_0", out _).Should().BeFalse();

        var material = doc.RootElement.GetProperty("materials")[0];
        material.TryGetProperty("alphaMode", out _).Should().BeFalse(
            "the legacy white double-sided material has no alphaMode override.");
        material.GetProperty("doubleSided").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    public void BuildGlb_SymbologyCountMismatch_Throws()
    {
        var features = NumericFeaturePair(
            new Dictionary<string, object?>(StringComparer.Ordinal),
            new Dictionary<string, object?>(StringComparer.Ordinal));
        var symbology = new[] { ResolvedSymbology.Default };

        var act = () => GeometryTileBuilder.BuildGlb(
            features,
            metadataAttributes: Array.Empty<SceneAttributeSchema>(),
            extrusion: null,
            perFeatureSymbology: symbology);

        act.Should().Throw<ArgumentException>().WithMessage("*one entry per feature*");
    }

    [UnitTest]
    public void BuildGlb_Int32Column_DecimalMaxValueClampsWithoutThrowing()
    {
        var features = NumericFeaturePair(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["height"] = decimal.MaxValue },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["height"] = decimal.MinValue });

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "height", FieldName = "height", SchemaType = "SCALAR", SchemaComponentType = "INT32" }
        };
        var warnings = new List<string>();

        Action act = () => GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null, warnings: warnings);
        act.Should().NotThrow<OverflowException>();

        var glb = GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null, warnings: warnings);
        var (byteOffset, _) = GetInt32BufferRange(glb, "height");
        var binPayload = ExtractBinChunk(glb);
        BinaryPrimitives.ReadInt32LittleEndian(binPayload.AsSpan(byteOffset, 4)).Should().Be(int.MaxValue);
        BinaryPrimitives.ReadInt32LittleEndian(binPayload.AsSpan(byteOffset + 4, 4)).Should().Be(int.MinValue);

        warnings.Should().Contain(w => w.Contains("height", StringComparison.Ordinal)
            && w.Contains("clamped", StringComparison.Ordinal));
    }

    private static SceneFeature[] NumericFeaturePair(
        Dictionary<string, object?> firstAttrs,
        Dictionary<string, object?> secondAttrs)
    {
        return new[]
        {
            new SceneFeature
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = SquareRing() },
                Attributes = firstAttrs
            },
            new SceneFeature
            {
                Id = 2,
                Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = SquareRing(offsetLon: 0.001) },
                Attributes = secondAttrs
            }
        };
    }

    private static (int ByteOffset, int ByteLength) GetInt64BufferRange(byte[] glb, string propertyId)
        => GetMetadataBufferRange(glb, propertyId, expectedAlignmentMod: 8);

    private static (int ByteOffset, int ByteLength) GetInt32BufferRange(byte[] glb, string propertyId)
        => GetMetadataBufferRange(glb, propertyId, expectedAlignmentMod: null);

    private static (int ByteOffset, int ByteLength) GetMetadataBufferRange(byte[] glb, string propertyId, int? expectedAlignmentMod)
    {
        var json = ExtractJsonChunk(glb);
        using var doc = JsonDocument.Parse(json);
        var viewIndex = doc.RootElement.GetProperty("extensions").GetProperty("EXT_structural_metadata")
            .GetProperty("propertyTables")[0]
            .GetProperty("properties").GetProperty(propertyId)
            .GetProperty("values").GetInt32();
        var bufferView = doc.RootElement.GetProperty("bufferViews")[viewIndex];
        var byteOffset = bufferView.GetProperty("byteOffset").GetInt32();
        var byteLength = bufferView.GetProperty("byteLength").GetInt32();
        if (expectedAlignmentMod is { } mod)
        {
            (byteOffset % mod).Should().Be(0,
                $"the {propertyId} bufferView must satisfy {mod}-byte alignment for the declared component type.");
        }
        return (byteOffset, byteLength);
    }

    [UnitTest]
    public void BuildGlb_ScalarColumnWithMissingValue_DeclaresANoDataValueNoFeatureHas()
    {
        var reading = BuildReadingColumn(int.MinValue, null, 0);

        var noData = reading.Definition.GetProperty("noData").GetInt32();

        noData.Should().NotBe(int.MinValue).And.NotBe(0);
        reading.Cells.Should().Equal(int.MinValue, noData, 0);
    }

    [UnitTest]
    public void BuildGlb_ScalarColumnWithoutMissingValues_DeclaresNoNoDataValue()
    {
        var reading = BuildReadingColumn(5, 7, 0);

        reading.Definition.TryGetProperty("noData", out _).Should().BeFalse();
        reading.Cells.Should().Equal(5, 7, 0);
    }

    private static (JsonElement Definition, int[] Cells) BuildReadingColumn(params int?[] readings)
    {
        var features = readings.Select(static (reading, index) => new SceneFeature
        {
            Id = index + 1,
            Geometry = new SceneFeatureGeometry { Kind = SceneGeometryKind.Polygon, Vertices = SquareRing(index * 0.001) },
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reading"] = reading }
        }).ToArray();
        var glb = GeometryTileBuilder.BuildGlb(
            features,
            [new SceneAttributeSchema { PropertyId = "reading", FieldName = "reading", SchemaType = "SCALAR", SchemaComponentType = "INT32" }],
            extrusion: null);

        using var gltf = JsonDocument.Parse(ExtractJsonChunk(glb));
        var metadata = gltf.RootElement.GetProperty("extensions").GetProperty("EXT_structural_metadata");
        var definition = metadata.GetProperty("schema").GetProperty("classes")
            .GetProperty("honua_feature_class").GetProperty("properties").GetProperty("reading").Clone();
        var view = gltf.RootElement.GetProperty("bufferViews")[metadata.GetProperty("propertyTables")[0]
            .GetProperty("properties").GetProperty("reading").GetProperty("values").GetInt32()];
        var bytes = ExtractBinChunk(glb).AsSpan(view.GetProperty("byteOffset").GetInt32(), view.GetProperty("byteLength").GetInt32());
        return (definition, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(bytes).ToArray());
    }

    private static byte[] BuildSimpleSquare()
    {
        var features = new[]
        {
            new SceneFeature
            {
                Id = 1,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Polygon,
                    Vertices = SquareRing()
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "alpha",
                    ["height"] = 10
                }
            },
            new SceneFeature
            {
                Id = 2,
                Geometry = new SceneFeatureGeometry
                {
                    Kind = SceneGeometryKind.Polygon,
                    Vertices = SquareRing(offsetLon: 0.001)
                },
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = "beta",
                    ["height"] = 20
                }
            }
        };

        var schemas = new[]
        {
            new SceneAttributeSchema { PropertyId = "name", FieldName = "name", SchemaType = "STRING", SchemaComponentType = "" },
            new SceneAttributeSchema { PropertyId = "height", FieldName = "height", SchemaType = "SCALAR", SchemaComponentType = "INT32" }
        };

        return GeometryTileBuilder.BuildGlb(features, schemas, extrusion: null);
    }

    private static SceneVertex[] SquareRing(double offsetLon = 0)
    {
        return new[]
        {
            new SceneVertex(-122.5 + offsetLon, 37.7, 0),
            new SceneVertex(-122.4 + offsetLon, 37.7, 0),
            new SceneVertex(-122.4 + offsetLon, 37.8, 0),
            new SceneVertex(-122.5 + offsetLon, 37.8, 0),
            new SceneVertex(-122.5 + offsetLon, 37.7, 0)
        };
    }

    private static string ExtractJsonChunk(byte[] glb)
    {
        // GLB header is 12 bytes; chunk header is 8 bytes (length + type).
        var jsonLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12, 4));
        var jsonBytes = glb.AsSpan(20, jsonLength);
        return Encoding.UTF8.GetString(jsonBytes).TrimEnd('\0', ' ');
    }

    private static byte[] ExtractBinChunk(byte[] glb)
    {
        var jsonLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12, 4));
        var binChunkOffset = 20 + jsonLength;
        var binLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(binChunkOffset, 4));
        return glb.AsSpan(binChunkOffset + 8, binLength).ToArray();
    }

    [UnitTest]
    public void BuildGlb_EmitsGltf20YUpCoordinatesAndRtcTranslation()
    {
        var vertex = new SceneVertex(-122.4194, 37.7749, 25.0);
        var (xEcef, yEcef, zEcef) = EcefCoordinateTransform.ToEcef(vertex.Longitude, vertex.Latitude, 25.0);
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Point,
                Vertices = [vertex]
            }
        };

        var glb = GeometryTileBuilder.BuildGlb(
            [feature],
            metadataAttributes: Array.Empty<SceneAttributeSchema>(),
            extrusion: null);
        using var doc = JsonDocument.Parse(ExtractJsonChunk(glb));
        var translation = doc.RootElement.GetProperty("nodes")[0].GetProperty("translation")
            .EnumerateArray().Select(e => e.GetDouble()).ToArray();

        doc.RootElement.GetProperty("asset").GetProperty("extras")
            .GetProperty("honuaUpAxis").GetString().Should().Be("Y");

        // glTF 2.0 Y-up: (X_gltf, Y_gltf, Z_gltf) = (X_ecef, Z_ecef, -Y_ecef)
        translation[0].Should().BeApproximately(xEcef, 1e-6);
        translation[1].Should().BeApproximately(zEcef, 1e-6);
        translation[2].Should().BeApproximately(-yEcef, 1e-6);

        var (nx, ny, nz) = EcefCoordinateTransform.ToGltfYUpNormal(0.1, 0.2, 0.3);
        nx.Should().BeApproximately(0.1, 1e-12);
        ny.Should().BeApproximately(0.3, 1e-12);
        nz.Should().BeApproximately(-0.2, 1e-12);
    }

    [UnitTest]
    public void BuildGlb_MultiPartGeometries_EmitsAllParts()
    {
        var part1 = new[] { new SceneVertex(-122.5, 37.7, 0), new SceneVertex(-122.4, 37.7, 0) };
        var part2 = new[] { new SceneVertex(-122.3, 37.8, 0), new SceneVertex(-122.2, 37.8, 0) };
        var multiLine = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.LineString,
                Vertices = [.. part1, .. part2],
                Parts = [part1, part2]
            }
        };

        var glb = GeometryTileBuilder.BuildGlb(
            [multiLine],
            metadataAttributes: Array.Empty<SceneAttributeSchema>(),
            extrusion: null);
        using var doc = JsonDocument.Parse(ExtractJsonChunk(glb));
        var count = doc.RootElement.GetProperty("accessors")[0].GetProperty("count").GetInt32();
        // 2 parts * 1 segment each * 2 endpoints = 4 vertices (no spurious connector segment).
        count.Should().Be(4);
    }

    [UnitTest]
    public void BuildGlb_ConcavePolygon_TriangulatesInsideShape()
    {
        // L-shaped concave polygon (6 unique vertices + closing duplicate).
        var lShape = new[]
        {
            new SceneVertex(0.0, 0.0, 0.0),
            new SceneVertex(0.002, 0.0, 0.0),
            new SceneVertex(0.002, 0.001, 0.0),
            new SceneVertex(0.001, 0.001, 0.0),
            new SceneVertex(0.001, 0.002, 0.0),
            new SceneVertex(0.0, 0.002, 0.0),
            new SceneVertex(0.0, 0.0, 0.0),
        };
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = lShape
            }
        };

        var glb = GeometryTileBuilder.BuildGlb([feature], Array.Empty<SceneAttributeSchema>(), extrusion: null);
        using var doc = JsonDocument.Parse(ExtractJsonChunk(glb));
        var count = doc.RootElement.GetProperty("accessors")[0].GetProperty("count").GetInt32();
        // Simple 6-vertex polygon produces exactly 4 triangles = 12 vertices.
        count.Should().Be(12);
    }

    [UnitTest]
    public void BuildGlb_PolygonWithHole_TriangulatesRingWithCourtyard()
    {
        var outer = new[]
        {
            new SceneVertex(0.0, 0.0, 0.0),
            new SceneVertex(0.010, 0.0, 0.0),
            new SceneVertex(0.010, 0.010, 0.0),
            new SceneVertex(0.0, 0.010, 0.0),
            new SceneVertex(0.0, 0.0, 0.0),
        };
        var hole = new[]
        {
            new SceneVertex(0.003, 0.003, 0.0),
            new SceneVertex(0.003, 0.007, 0.0),
            new SceneVertex(0.007, 0.007, 0.0),
            new SceneVertex(0.007, 0.003, 0.0),
            new SceneVertex(0.003, 0.003, 0.0),
        };
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = outer,
                InteriorRings = [hole],
                InteriorRingCount = 1
            }
        };

        var glb = GeometryTileBuilder.BuildGlb([feature], Array.Empty<SceneAttributeSchema>(), extrusion: null);
        using var doc = JsonDocument.Parse(ExtractJsonChunk(glb));
        var count = doc.RootElement.GetProperty("accessors")[0].GetProperty("count").GetInt32();
        // Square with square hole has 8 vertices and triangulates into 8 triangles (24 vertices), not 2.
        count.Should().Be(24);
    }
}
