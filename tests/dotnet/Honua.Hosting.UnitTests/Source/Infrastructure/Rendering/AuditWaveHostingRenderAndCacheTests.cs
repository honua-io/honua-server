// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Tiles;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Infrastructure.Rendering;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class AuditWaveHostingRenderAndCacheTests
{
    // HRND-01
    [UnitTest]
    public async Task LayerValidationHelpers_ValidateCollectionWriteAccessV2_ForwardsExplicitInsertOperation()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "city" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["inserter"] },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = "svc-1",
            ResourceId = "res-1",
            LayerIndex = 0,
            IsPrimary = true,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Revision = 1,
                Services = [service],
                Resources = [resource],
                Publications = [publication],
            },
            "etag-1",
            DateTimeOffset.UtcNow);

        var roleStore = Substitute.For<IRoleStore>();
        roleStore.GetEffectivePermissionsAsync("u1", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new EffectivePermissions
            {
                UserId = "u1",
                Roles = ["inserter"],
                Permissions = [new PermissionGrant { Service = "city", Layer = "parcels", Operation = "insert" }],
            });

        using var sp = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMetadataV2GraphProvider>(new StaticGraphProvider(snapshot))
            .AddSingleton(roleStore)
            .AddSingleton<IPermissionResolver>(new PermissionResolver(roleStore))
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(Options.Create(new RbacOptions()))
            .BuildServiceProvider();

        var context = new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(ClaimTypes.Role, "inserter")],
                "Test")),
        };

        var insertResult = await LayerValidationHelpers.ValidateCollectionWriteAccessV2Async(
            context, "parcels", requiredProtocol: null, operation: AuthorizationOperation.Insert);
        insertResult.IsValid.Should().BeTrue();
    }

    // HRND-02
    [UnitTest]
    public void ExpressionEvaluator_TryParseColor_ReversedParenthesesReturnsFalseWithoutThrowing()
    {
        ExpressionEvaluator.TryParseColor("rgb)(", out _).Should().BeFalse();
        ExpressionEvaluator.TryParseColor("hsl)(", out _).Should().BeFalse();
        ExpressionEvaluator.TryParseColor("rgba)(1,2,3)", out _).Should().BeFalse();
        ExpressionEvaluator.TryParseColor("hsla)(1,2%,3%)", out _).Should().BeFalse();
    }

    // HRND-03
    [UnitTest]
    public void Cql2FilterProcessor_RewriteStacCoreQueryables_PreservesInequalityDirectionWhenCollectionOnRhs()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "items" },
        };
        var expr = new BinaryExpression(
            new Literal("a", LiteralType.Text),
            BinaryOperator.LessThan,
            new PropertyReference("collection"));

        var rewritten = Cql2FilterProcessor.RewriteStacCoreQueryables(expr, resource, collectionId: "b");
        rewritten.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)rewritten;
        binary.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(1L);
    }

    // HRND-04
    [UnitTest]
    public void SkiaMapRenderer_RenderLegendSwatch_OddLengthDashArraySucceeds()
    {
        var layers = StyleTranslator.ParseStyleLayers(
            """{"version":8,"layers":[{"id":"dashed","type":"line","paint":{"line-color":"#ff0000","line-width":2,"line-dasharray":[5]}}]}""");
        var styleLayer = layers[0];

        var png = SkiaMapRenderer.RenderLegendSwatch(styleLayer, MetadataV2GeometryType.LineString);
        png.Should().NotBeNullOrEmpty();
    }

    // HRND-05
    [UnitTest]
    public async Task VectorTileQuery_ForLayerAsync_EnforcesFieldMaskSourceWhenNoHiddenSchemaFields()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "secret_note", Type = MetadataV2FieldType.String, Hidden = false },
            ],
        };
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(resource, Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_note"));

        using var sp = new ServiceCollection()
            .AddSingleton(maskSource)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = sp };
        var query = new FeatureQuery { Where = "secret_note = 'classified'" };

        var result = await VectorTileQuery.ForLayerAsync(context, new TileLayerSource(resource, null), query);
        result.IsRefused.Should().BeTrue();
        result.Value.EnforcedMaskedFields.Should().Contain("secret_note");
    }

    // HRND-06
    [UnitTest]
    public void SkiaFeatureDrawing_RenderCirclePoints_Batched1024PointsPreservesCenterFillColor()
    {
        var writer = new WKBWriter();
        var wkb = writer.Write(new Point(50, 50));
        var features = new List<Feature>(1024);
        for (var i = 0; i < 1024; i++)
        {
            features.Add(new Feature
            {
                Id = i + 1,
                Attributes = ImmutableDictionary<string, object?>.Empty,
                Geometry = wkb,
            });
        }

        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        var style = new ResolvedCircleStyle
        {
            FillColor = SKColors.Red,
            Radius = 10f,
            StrokeColor = SKColors.Black,
            StrokeWidth = 4f,
        };

        SkiaFeatureDrawing.RenderCirclePoints(
            canvas,
            features,
            (x, y) => new SKPoint((float)x, (float)y),
            style);

        var center = bitmap.GetPixel(50, 50);
        center.Should().Be(SKColors.Red);
    }

    // HRND-07 / CORE-05
    [UnitTest]
    public void WkbGeometryValidator_RejectsInfiniteZAndMOrdinatesOnAnyVertex()
    {
        var validator = new WkbGeometryValidator(
            Options.Create(new LimitsOptions()),
            Substitute.For<IGeometryTopologyValidator>(),
            NullLogger.Instance);

        // ISO WKB Point Z (type 1001) with +Infinity Z
        var pointZ = new byte[1 + 4 + (3 * 8)];
        pointZ[0] = 1; // little endian
        BinaryPrimitives.WriteUInt32LittleEndian(pointZ.AsSpan(1, 4), 1001u);
        BinaryPrimitives.WriteDoubleLittleEndian(pointZ.AsSpan(5, 8), 10.0);
        BinaryPrimitives.WriteDoubleLittleEndian(pointZ.AsSpan(13, 8), 20.0);
        BinaryPrimitives.WriteDoubleLittleEndian(pointZ.AsSpan(21, 8), double.PositiveInfinity);

        var pointResult = validator.ValidateWkb(pointZ);
        pointResult.IsValid.Should().BeFalse();

        // ISO WKB LineString Z (type 1002) with finite first vertex and -Infinity Z on second vertex
        var lineZ = new byte[1 + 4 + 4 + (2 * 3 * 8)];
        lineZ[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(lineZ.AsSpan(1, 4), 1002u);
        BinaryPrimitives.WriteUInt32LittleEndian(lineZ.AsSpan(5, 4), 2u);
        BinaryPrimitives.WriteDoubleLittleEndian(lineZ.AsSpan(9, 8), 0.0);
        BinaryPrimitives.WriteDoubleLittleEndian(lineZ.AsSpan(17, 8), 0.0);
        BinaryPrimitives.WriteDoubleLittleEndian(lineZ.AsSpan(25, 8), 10.0);
        BinaryPrimitives.WriteDoubleLittleEndian(lineZ.AsSpan(33, 8), 1.0);
        BinaryPrimitives.WriteDoubleLittleEndian(lineZ.AsSpan(41, 8), 1.0);
        BinaryPrimitives.WriteDoubleLittleEndian(lineZ.AsSpan(49, 8), double.NegativeInfinity);

        var lineResult = validator.ValidateWkb(lineZ);
        lineResult.IsValid.Should().BeFalse();
    }

    // HRND-08
    [UnitTest]
    public void CoordinateTransformer_AdjustExtentForScale_WorldScaleGeographicClampsToWorldWidth()
    {
        var result = CoordinateTransformer.AdjustExtentForScale(
            new SkiaMapRenderer.RenderExtent(0, -10, 20, 10),
            scaleDenominator: 200_000_000,
            imageWidth: 1024,
            imageHeight: 512,
            dpi: 96,
            srid: 4326);

        result.MinX.Should().BeGreaterThanOrEqualTo(-180.0);
        result.MaxX.Should().BeLessThanOrEqualTo(180.0);
        CoordinateTransformer.GetEffectiveWidth(result).Should().BeGreaterThanOrEqualTo(359.0);
    }

    // HRND-09
    [UnitTest]
    public void TileExportGridPlanner_Create_SubUlpBoundaryBboxStillCoversAtLeastOneTile()
    {
        var plan = new TileExportJobPlan
        {
            SourceKind = TileExportSourceKind.Map,
            ResourceId = "map-1",
            Source = new TileExportMapSourceDescriptor(
                MetadataRevision: 1,
                Layers: [new TileExportMapLayerSelection("layer-1", "default", 1)],
                DataWatermark: TileExportMapPublicationPolicy.Watermark(1),
                SubmissionReuseScope: null),
            ZoomLevels = [1, 2],
            West = 0.0,
            South = -1.0,
            East = 1e-14,
            North = 1.0,
            TileImageFormat = "PNG",
            PackageFormat = TileExportPackageFormat.Zip,
            MaxTiles = 1000,
            MaxArtifactBytes = 10_000_000,
            RetentionSeconds = 3600,
        };

        var grid = TileExportGridPlanner.Create(plan);
        grid.TotalTileCount.Should().BeGreaterThan(0);
        grid.Tiles.Should().NotBeEmpty();
    }

    // CORE-01
    [UnitTest]
    public void OutputCachingRegistration_RegistersOgcGmlApplicationSchemaPolicy()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        OutputCachingRegistration.ConfigureOutputCaching(services, config);

        using var sp = services.BuildServiceProvider();
        var options = sp.GetRequiredService<IOptions<OutputCacheOptions>>().Value;
        var namedPoliciesProp = typeof(OutputCacheOptions).GetProperty(
            "NamedPolicies",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        namedPoliciesProp.Should().NotBeNull();
        var policies = namedPoliciesProp!.GetValue(options) as System.Collections.IDictionary;
        policies.Should().NotBeNull();
        policies!.Contains("OgcGmlApplicationSchema").Should().BeTrue();
    }

    // CORE-10
    [UnitTest]
    public async Task CacheServiceResponseCache_LocalVersionCache_ScopesByAmbientSchema()
    {
        using var cacheService = new InMemoryCacheService(
            Options.Create(new CacheOptions()),
            NullLogger<InMemoryCacheService>.Instance,
            Substitute.For<IPerformanceMonitor>());
        var responseCache = new CacheServiceResponseCache(cacheService);
        const string key = "query:featureserver:service:city:layer:1:test";
        var payload = new CachedResponse(Encoding.UTF8.GetBytes("{}"), "application/json", "etag");

        var schema = new SchemaContext();
        try
        {
            schema.CurrentSchema = "schema_a";
            await responseCache.RemoveByPatternAsync("query:featureserver:service:*:layer:1:*");
            _ = await responseCache.GetAsync<CachedResponse>(key);

            schema.CurrentSchema = "schema_b";
            await responseCache.SetAsync(key, payload, TimeSpan.FromMinutes(5));
            var hit = await responseCache.GetAsync<CachedResponse>(key);
            hit.Should().NotBeNull();
            hit!.ETag.Should().Be("etag");
            hit.ContentType.Should().Be("application/json");
        }
        finally
        {
            schema.CurrentSchema = null;
        }
    }

    // CORE-14
    [UnitTest]
    public async Task GeoParquetFeatureWriter_V2ArtifactExport_HandlesEarly64MiBRowGroupFlush()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "big_text_points" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false },
                new MetadataV2Field { Name = "blob", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field
                {
                    Name = "geom",
                    Type = MetadataV2FieldType.Geometry,
                    Nullable = true,
                    SemanticRoles = ["geometry.primary"],
                },
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "geom",
            },
        };

        var wkb = new WKBWriter().Write(new Point(-122.4, 37.8));
        var oneMiB = new string('x', 1024 * 1024);

        async IAsyncEnumerable<Feature> GenerateFeatures()
        {
            for (var i = 1; i <= 65; i++)
            {
                var attrs = ImmutableDictionary<string, object?>.Empty
                    .Add("objectid", (long)i)
                    .Add("blob", oneMiB);
                yield return new Feature { Id = i, Attributes = attrs, Geometry = wkb };
            }

            await Task.CompletedTask;
        }

        var options = new GeoParquetStreamEncodingOptions
        {
            Version = GeoParquetOutputVersion.V2_0,
            ReturnGeometry = true,
            OutputSrid = 4326,
            EncodingLimits = new GeoParquetLimits
            {
                RowsPerRowGroup = 16_384,
                MaxRowsPerBatch = 10,
                MaxEstimatedBatchBytes = 32 * 1024 * 1024,
                MaxEstimatedInputBytes = 512 * 1024 * 1024,
                MaxResponseBytes = 256 * 1024 * 1024,
                MaxArtifactBytes = 256L * 1024 * 1024,
                CompressWithZstd = true,
                OrderByBboxHilbert = false,
            },
        };

        var (stream, _) = await GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(
            GenerateFeatures(), resource, options, CancellationToken.None);
        await using (stream)
        {
            stream.Length.Should().BeGreaterThan(0);
        }
    }

    // OGC-05
    [UnitTest]
    public void SpatialReferenceHelpers_NorthingFirstProjectedEpsgCrss_ResolveNorthEastAxisOrder()
    {
        SpatialReferenceHelpers.TryParseCrsDefinition("EPSG:3035", out var epsg3035).Should().BeTrue();
        epsg3035.IsGeographic.Should().BeFalse();
        epsg3035.AxisOrder.Should().Be(AxisOrder.NorthEast);

        SpatialReferenceHelpers.TryParseCrsDefinition("EPSG:2193", out var epsg2193).Should().BeTrue();
        epsg2193.IsGeographic.Should().BeFalse();
        epsg2193.AxisOrder.Should().Be(AxisOrder.NorthEast);

        SpatialReferenceHelpers.TryParseCrsDefinition("EPSG:3857", out var epsg3857).Should().BeTrue();
        epsg3857.AxisOrder.Should().Be(AxisOrder.EastNorth);
    }

    // OGC-07
    [UnitTest]
    public async Task MetadataDocumentByteCache_AuthenticatedRlsUsers_DoNotShareCachedExtentAcrossCallers()
    {
        var cache = new MetadataDocumentByteCache();
        var rlsSource = Substitute.For<IRowLevelSecurityFilterSource>();
        using var sp = new ServiceCollection()
            .AddLogging()
            .AddSingleton(cache)
            .AddSingleton(rlsSource)
            .BuildServiceProvider();

        async Task<string> FetchForUserAsync(string userId, string extent)
        {
            var context = new DefaultHttpContext
            {
                RequestServices = sp,
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, userId)],
                    "JwtBearer")),
            };
            context.Response.Body = new MemoryStream();
            var result = await MetadataDocumentByteCache.GetOrBuildJsonAsync(
                context,
                new JsonMetadataCacheRequest<ExtentDoc>
                {
                    CacheKey = "ogc-collection:events",
                    TypeInfo = ExtentDocJsonContext.Default.ExtentDoc,
                    BuildAsync = () => Task.FromResult(new ExtentDoc(extent)),
                });
            await result.ExecuteAsync(context);
            return Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        }

        var bodyA = await FetchForUserAsync("user-a", "2020-01-01/2026-12-31");
        var bodyB = await FetchForUserAsync("user-b", "2024-01-01/2024-12-31");

        bodyA.Should().Contain("2020-01-01");
        bodyB.Should().Contain("2024-01-01");
        bodyB.Should().NotContain("2020-01-01");
    }

    [UnitTest]
    public void SkiaFeatureDrawing_ShouldApplyDash_RejectsExcessivePathLengthAndInvalidPatterns()
    {
        using var longPath = new SKPath();
        longPath.MoveTo(0f, 0f);
        longPath.LineTo(2_900_000f, 0f);
        using var shortPath = new SKPath();
        shortPath.MoveTo(0f, 0f);
        shortPath.LineTo(400f, 0f);

        SkiaFeatureDrawing.ShouldApplyDash(longPath, [1f, 2f]).Should().BeFalse();
        SkiaFeatureDrawing.ShouldApplyDash(shortPath, [1f, 2f]).Should().BeTrue();
        SkiaFeatureDrawing.ShouldApplyDash(shortPath, [0f, 0f]).Should().BeFalse();
        SkiaFeatureDrawing.ShouldApplyDash(shortPath, [float.NaN, 2f]).Should().BeFalse();
    }

    private sealed class StaticGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}

internal sealed record ExtentDoc(string Interval);

[JsonSerializable(typeof(ExtentDoc))]
internal sealed partial class ExtentDocJsonContext : JsonSerializerContext;
