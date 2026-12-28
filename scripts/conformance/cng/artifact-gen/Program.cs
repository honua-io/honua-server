// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

// CNG conformance artifact generator.
//
// Drives honua's own cloud-native writers to emit the artifacts that the lane
// then validates with the canonical first-party tools:
//   - GeoParquet 1.1.0      <- GeoParquetFeatureWriter   (-> `gpq validate`)
//   - PMTiles v3 archive    <- PMTilesWriter             (-> `pmtiles verify`)
//   - 3D Tiles tileset.json <- TilesetDocumentWriter     (-> `3d-tiles-validator`)
//   - glTF 2.0 GLB content  <- GeometryTileBuilder        (-> `gltf_validator`)
//   - GeoTIFF COG tile      <- CogMetadataExtractor +    (-> rasterio / rio-cogeo
//                              CogTiffTileEncoder            / gdalinfo)
//   - Decoded Zarr subset   <- ZarrSubsetReader          (-> numpy oracle)
//
// The last two exist because the lane's COG and Zarr cells previously validated
// `rio_cogeo` and `xarray` output with no Honua code in the loop (#4398). Honua
// now consumes those third-party fixtures over counted HTTP range requests and
// the canonical clients validate what Honua emitted.
//
// GeoParquet here additionally cross-checks the same writer the live
// FeatureServer `f=parquet` path uses, so the lane can compare the offline and
// HTTP encodings if needed; the lane's primary GeoParquet/FlatGeobuf evidence is
// still fetched live from the seeded store-backed FeatureServer.
//
// Usage: dotnet run --project <this> -- <output-directory> [canonical-fixture-directory]
// Emits: <out>/honua.parquet, <out>/honua.pmtiles,
//        <out>/3dtiles/tileset.json, <out>/3dtiles/content.glb,
//        <out>/honua.cog.tif, <out>/honua-consumer-evidence.json

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Cng.ArtifactGen;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.Infrastructure.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

if (args.Length >= 3 && string.Equals(args[0], "--geozarr-only", StringComparison.Ordinal))
{
    var geoFixtureDir = args[1];
    var geoOutDir = args[2];
    Directory.CreateDirectory(geoOutDir);
    var geoEvidence = await GeoZarrConsumerArtifacts.GenerateAsync(geoFixtureDir).ConfigureAwait(false);
    var geoOutPath = Path.Join(geoOutDir, "geozarr-consumer-evidence.json");
    await File.WriteAllTextAsync(
        geoOutPath,
        geoEvidence.ToJsonString(new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
    Console.WriteLine($"GeoZarr consumer evidence: {geoOutPath}");
    return 0;
}

var outDir = args.Length > 0 ? args[0] : "cng-artifacts";
var fixtureDir = args.Length > 1 ? args[1] : outDir;
Directory.CreateDirectory(outDir);

await GenerateGeoParquetAsync(Path.Join(outDir, "honua.parquet")).ConfigureAwait(false);
await GeneratePMTilesAsync(Path.Join(outDir, "honua.pmtiles")).ConfigureAwait(false);
GenerateThreeDTiles(Path.Join(outDir, "3dtiles"));
await GenerateConsumerArtifactsAsync(fixtureDir, outDir).ConfigureAwait(false);

Console.WriteLine($"CNG artifacts written to {Path.GetFullPath(outDir)}");
return 0;

// --- Honua-consumed cloud-native artifacts --------------------------------

// Fails loudly rather than silently degrading: a missing canonical input means
// the lane would fall back to validating third-party output for COG and Zarr,
// which is exactly the false proof #4398 was filed for.
static async Task GenerateConsumerArtifactsAsync(string fixtures, string outputDirectory)
{
    var cogSource = Path.Join(fixtures, HonuaConsumerArtifacts.CogSourceKey);
    if (!File.Exists(cogSource))
    {
        throw new FileNotFoundException(
            $"Canonical COG input '{cogSource}' is missing. Run generate-canonical-fixtures.py before the artifact generator.",
            cogSource);
    }

    var evidence = await HonuaConsumerArtifacts.GenerateAsync(fixtures, outputDirectory).ConfigureAwait(false);
    var evidencePath = Path.Join(outputDirectory, "honua-consumer-evidence.json");
    await File.WriteAllTextAsync(
        evidencePath,
        evidence.ToJsonString(new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
    Console.WriteLine($"Honua consumer evidence: {evidencePath}");
}

// --- GeoParquet 1.1.0 -----------------------------------------------------

static async Task GenerateGeoParquetAsync(string path)
{
    var resource = CreateGeoParquetResource();
    var features = CreateGeoParquetFeatures();

    var (payload, _) = await GeoParquetFeatureWriter.FormatAsGeoParquetAsync(
        new GeoParquetPage(QueryResult<Feature>.Create(features.Length, [.. features]), resource),
        new GeoParquetStreamEncodingOptions
        {
            ObjectIdFieldName = "objectid",
            ReturnGeometry = true,
            OutputSrid = 4326,
            ReturnZ = false,
            ReturnM = false,
            GeometryLimits = new GeometryLimits(),
        }).ConfigureAwait(false);

    await File.WriteAllBytesAsync(path, payload).ConfigureAwait(false);
    Console.WriteLine($"GeoParquet: {path} ({payload.Length} bytes, {features.Length} features)");
}

static Feature[] CreateGeoParquetFeatures()
{
    var wkbWriter = new WKBWriter();
    GeoParquetSample[] samples =
    [
        new() { Id = 1, Lon = -122.4194, Lat = 37.7749, Name = "Harbor City", Population = 1000000, Ratio = 0.91, Active = true },
        new() { Id = 2, Lon = -122.2711, Lat = 37.8044, Name = "Baytown", Population = 430000, Ratio = 0.42, Active = true },
        new() { Id = 3, Lon = 0.0, Lat = 51.4779, Name = "Meridian Marker", Population = 0, Ratio = 0.0, Active = false },
    ];

    return [.. samples.Select(sample => Feature.Create(
        sample.Id,
        wkbWriter.Write(new Point(sample.Lon, sample.Lat) { SRID = 4326 }),
        new Dictionary<string, object?>
        {
            ["objectid"] = sample.Id,
            ["name"] = sample.Name,
            ["population"] = sample.Population,
            ["ratio"] = sample.Ratio,
            ["active"] = sample.Active,
        }.ToImmutableDictionary()))];
}

static MetadataV2Object CreateGeoParquetResource()
    => new()
    {
        Metadata = new MetadataV2ObjectMetadata
        {
            Id = "cng-layer",
            Name = "cng_features",
            Description = "CNG conformance layer",
        },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 255, Nullable = true },
            new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer, Nullable = true },
            new MetadataV2Field { Name = "ratio", Type = MetadataV2FieldType.Double, Nullable = true },
            new MetadataV2Field { Name = "active", Type = MetadataV2FieldType.Boolean, Nullable = true },
            new MetadataV2Field
            {
                Name = "shape",
                Type = MetadataV2FieldType.Geometry,
                Nullable = true,
                SemanticRoles = ["geometry.primary"],
            },
        ],
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Point,
            PrimaryGeometryField = "shape",
        },
    };

// --- PMTiles v3 -----------------------------------------------------------

static async Task GeneratePMTilesAsync(string path)
{
    // honua's MVT path stores already-encoded vector tiles; the PMTiles archive
    // wraps them. `pmtiles verify` validates the v3 header, the root/leaf
    // directory tree, clustered ordering and tile offsets — not the inner MVT
    // geometry — so deterministic non-empty payloads exercise the archive
    // structure the writer produces. Spread tiles across a few z/x/y so the
    // Hilbert-ordered directory has multiple entries to verify.
    var writer = new PMTilesWriter(
        tileCompression: PMTilesCompression.Gzip,
        internalCompression: PMTilesCompression.Gzip);

    for (var z = 0; z <= 2; z++)
    {
        var width = 1 << z;
        for (var x = 0; x < width; x++)
        {
            for (var y = 0; y < width; y++)
            {
                writer.AddTile(z, x, y, MakeTilePayload(z, x, y));
            }
        }
    }

    var metadata = new PMTilesArchiveMetadata
    {
        MinLon = -180,
        MinLat = -90,
        MaxLon = 180,
        MaxLat = 90,
        MinZoom = 0,
        MaxZoom = 2,
        Attribution = "Honua CNG conformance lane",
        Description = "Deterministic valid MVT fixture emitted by Honua PMTilesWriter",
    };

    await using var stream = File.Create(path);
    var bytes = await writer.WriteAsync(stream, metadata).ConfigureAwait(false);
    if (bytes <= 16384)
    {
        throw new InvalidOperationException("PMTiles fixture must exceed the canonical client's 16 KiB header prefetch.");
    }
    Console.WriteLine($"PMTiles archive: {path} ({bytes} bytes, {writer.TileCount} tiles)");
}

// Same minimal MVT 2.1 wire shape as PMTilesArchiveRoundTripTests.MiniMvt,
// with real string attributes so compressed tiles exceed the client's header prefetch.
static byte[] MakeTilePayload(int z, int x, int y)
{
    var name = $"cng-{z}-{x}-{y}";
    var attribute = string.Concat(Enumerable.Range(0, 32).Select(block =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"cng-mvt:{z}:{x}:{y}:{block}"))).ToLowerInvariant()));
    using var geometry = new MemoryStream();
    WriteMvtVarint(geometry, 9); // MoveTo, one point.
    WriteMvtVarint(geometry, (ulong)((100 + x) << 1));
    WriteMvtVarint(geometry, (ulong)((200 + y) << 1));
    using var feature = new MemoryStream();
    WriteMvtField(feature, 1, 1); // id
    WriteMvtBytes(feature, 2, [0, 0, 1, 1]); // name and fixture attribute tags
    WriteMvtField(feature, 3, 1); // POINT
    WriteMvtBytes(feature, 4, geometry.ToArray());
    using var layer = new MemoryStream();
    WriteMvtBytes(layer, 1, Encoding.UTF8.GetBytes(name));
    WriteMvtBytes(layer, 2, feature.ToArray());
    foreach (var key in new[] { "name", "fixture" })
    {
        WriteMvtBytes(layer, 3, Encoding.UTF8.GetBytes(key));
    }
    foreach (var value in new[] { name, attribute })
    {
        using var encoded = new MemoryStream();
        WriteMvtBytes(encoded, 1, Encoding.UTF8.GetBytes(value));
        WriteMvtBytes(layer, 4, encoded.ToArray());
    }
    WriteMvtField(layer, 5, 4096); // extent
    WriteMvtField(layer, 15, 2); // MVT version
    using var tile = new MemoryStream();
    WriteMvtBytes(tile, 3, layer.ToArray());
    return tile.ToArray();
}

static void WriteMvtField(Stream stream, int field, ulong value)
{
    WriteMvtVarint(stream, (ulong)(field << 3));
    WriteMvtVarint(stream, value);
}

static void WriteMvtBytes(Stream stream, int field, byte[] bytes)
{
    WriteMvtVarint(stream, (ulong)((field << 3) | 2));
    WriteMvtVarint(stream, (ulong)bytes.Length);
    stream.Write(bytes);
}

static void WriteMvtVarint(Stream stream, ulong value)
{
    while (value >= 128)
    {
        stream.WriteByte((byte)((value & 127) | 128));
        value >>= 7;
    }
    stream.WriteByte((byte)value);
}

// --- 3D Tiles + glTF ------------------------------------------------------

static void GenerateThreeDTiles(string dir)
{
    var contentDir = Path.Join(dir, "content");
    Directory.CreateDirectory(contentDir);

    // Build a small polygon footprint near San Francisco and extrude it into a
    // vertical prism so the GLB carries real triangle geometry that
    // gltf_validator can validate.
    var features = new List<SceneFeature>
    {
        new()
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices =
                [
                    new SceneVertex(-122.4200, 37.7740, 0),
                    new SceneVertex(-122.4180, 37.7740, 0),
                    new SceneVertex(-122.4180, 37.7760, 0),
                    new SceneVertex(-122.4200, 37.7760, 0),
                    new SceneVertex(-122.4200, 37.7740, 0),
                ],
            },
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = "CNG Building",
                ["height"] = 25.0,
            },
        },
    };

    var attributes = new List<SceneAttributeSchema>
    {
        new() { PropertyId = "name", FieldName = "name", SchemaType = "STRING" },
        new() { PropertyId = "height", FieldName = "height", SchemaType = "SCALAR", SchemaComponentType = "FLOAT32" },
    };

    var extrusion = new Honua.Core.Features.Metadata.Domain.V2.MetadataV2ExtrusionInfo
    {
        HeightField = "height",
        DefaultHeight = 25.0,
    };

    var glb = GeometryTileBuilder.BuildGlb(
        features,
        attributes,
        extrusion,
        generatorTag: "honua-cng-conformance");

    var glbPath = Path.Join(contentDir, "0.glb");
    File.WriteAllBytes(glbPath, glb);
    Console.WriteLine($"glTF GLB content: {glbPath} ({glb.Length} bytes)");

    // Bounding region [west, south, east, north] in degrees, plus the extruded
    // vertical extent. geometricError must be positive for the root tile.
    var tileset = TilesetDocumentWriter.Build(
        boundingRegionDegrees: [-180.0, -90.0, 180.0, 90.0],
        minHeightMeters: 0.0,
        maxHeightMeters: 100.0,
        geometricError: 16.0,
        tileContentUris: ["content/0.glb"],
        generatorTag: "honua-cng-conformance");

    var tilesetBytes = TilesetDocumentWriter.Serialize(tileset);
    var tilesetPath = Path.Join(dir, "tileset.json");
    File.WriteAllBytes(tilesetPath, tilesetBytes);
    Console.WriteLine($"3D Tiles tileset: {tilesetPath} ({tilesetBytes.Length} bytes)");
}

file sealed class GeoParquetSample
{
    public required long Id { get; init; }
    public required double Lon { get; init; }
    public required double Lat { get; init; }
    public required string Name { get; init; }
    public required int Population { get; init; }
    public required double Ratio { get; init; }
    public required bool Active { get; init; }
}
