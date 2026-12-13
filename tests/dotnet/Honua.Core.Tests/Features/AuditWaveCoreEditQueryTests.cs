// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests.Features;

public sealed class AuditWaveCoreEditQueryTests
{
    [UnitTest]
    public void CEQ01_FeatureAttributeValidator_RejectsOutOfRangeBigIntegerAndFloatOverflow()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-num", Name = "num" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "big", Type = MetadataV2FieldType.BigInteger },
                new MetadataV2Field { Name = "flt", Type = MetadataV2FieldType.Float },
            ],
        };

        var options = new AttributeValidationOptions { Profile = AttributeValidationProfile.Strict };

        var bigOverflow = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["big"] = 1e20d },
            options);
        bigOverflow.IsValid.Should().BeFalse("1e20 overflows Int64");

        var bigExactBoundary = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["big"] = 9223372036854775808.0d },
            options);
        bigExactBoundary.IsValid.Should().BeFalse("2^63 exceeds Int64.MaxValue");

        var floatOverflow = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["flt"] = 1e100d },
            options);
        floatOverflow.IsValid.Should().BeFalse("1e100 exceeds float.MaxValue");

        var valid = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["big"] = -9223372036854775808.0d, ["flt"] = 3.25e38d },
            options);
        valid.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public async Task CEQ03_LayerReadSecurityResolver_RejectsHiddenSchemaFieldsAndUnindexedCallerReads()
    {
        var hiddenResource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-hidden", Name = "hidden" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "secret_col", Type = MetadataV2FieldType.String, Hidden = true },
            ],
        };

        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            Resources = [hiddenResource],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "sb-1", Name = "sb-1" },
                    ResourceId = "res-hidden",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    StorageLayerId = 10,
                },
            ],
        };

        var provider = new StaticMetadataV2GraphProvider(graph);
        // Even with rejectPermanentFilter=false and no RLS/field-mask sources, hidden schema fields must be rejected.
        var noSourceResolver = new LayerReadSecurityResolver(provider, null, null, null);
        var hiddenAct = () => noSourceResolver.EnsureNoUnenforcedPolicyAsync(
            "SqlServer",
            layerId: 10,
            boundResource: null,
            rejectPermanentFilter: false,
            CancellationToken.None);
        await hiddenAct.Should().ThrowAsync<NotSupportedException>();

        // Unindexed layer on a caller read must fail closed with ResourceAccessDeniedException.
        var rlsSource = Substitute.For<IRowLevelSecurityFilterSource>();
        rlsSource.IsCallerRead.Returns(true);
        var callerResolver = new LayerReadSecurityResolver(provider, null, rlsSource, null);
        var unindexedAct = () => callerResolver.EnsureNoUnenforcedPolicyAsync(
            "SqlServer",
            layerId: 999,
            boundResource: null,
            rejectPermanentFilter: false,
            CancellationToken.None);
        await unindexedAct.Should().ThrowAsync<ResourceAccessDeniedException>();
    }

    [UnitTest]
    public async Task CEQ04_FeatureFigureBatch_HistogramBoundariesDoNotOverflowOnWideRanges()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-hist", Name = "hist" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [new MetadataV2Field { Name = "val", Type = MetadataV2FieldType.Double }],
        };

        BinDefinition? capturedBin = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?>
                {
                    ["figure_min"] = 0.0,
                    ["figure_max"] = 1e308,
                    ["figure_count"] = 10L,
                }));
        reader.QueryBinsAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<BinDefinition>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedBin = call.Arg<BinDefinition>();
                return ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty;
            });

        var batch = new FeatureFigureBatch(
            new FeatureFigureSource(reader, 1, new FeatureQuery()),
            resource,
            new FeatureFigureLimits(MaxFigures: 10, MaxGroups: 100, MaxHistogramBins: 10));

        var outcomes = await batch.RunAsync(
            [new FeatureFigureRequest("wide", FeatureFigureKind.Histogram) { Field = "val", Bins = 4 }],
            CancellationToken.None);

        outcomes.Should().ContainSingle().Which.Should().BeOfType<HistogramFigureOutcome>();
        capturedBin.Should().NotBeNull();
        var bounds = capturedBin!.Value.Boundaries!.Value;
        bounds.Length.Should().Be(5);
        bounds.Should().OnlyContain(b => double.IsFinite(b));
        for (var i = 1; i < bounds.Length; i++)
        {
            bounds[i].Should().BeGreaterThan(bounds[i - 1]);
        }
    }

    [UnitTest]
    public void CEQ05_WkbSridNormalizer_HasZOrMOrdinatesDetectsChildIn2DGeometryCollection()
    {
        // 2D-headed GEOMETRYCOLLECTION (type 7) containing 1 POINT Z (EWKB type 0x80000001).
        var wkb = new byte[1 + 4 + 4 + 1 + 4 + 24];
        wkb[0] = 1; // little-endian
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1, 4), 7u); // GeometryCollection (2D header)
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(5, 4), 1u); // 1 child
        wkb[9] = 1; // little-endian child
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(10, 4), 0x80000001u); // Point Z
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(14, 8), 1.0);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(22, 8), 2.0);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(30, 8), 3.0);

        WkbSridNormalizer.HasZOrMOrdinates(wkb).Should().BeTrue();
    }

    [UnitTest]
    public void CEQ06_CatalogAccessSettings_MatchDetectsAliasRetargetWmsProtectedLayersAndRules()
    {
        const string prior = """
            {
              "servicePathAliases": [{ "tenant": "t1", "folderName": "f", "publicName": "roads", "targetFacetIds": ["svc-internal"] }],
              "wmsProtectedLayers": "challenge",
              "attributeRules": [{ "name": "r1", "scriptExpression": "$feature.a > 0" }]
            }
            """;
        const string retargetedAlias = """
            {
              "servicePathAliases": [{ "tenant": "t1", "folderName": "f", "publicName": "roads", "targetFacetIds": ["svc-public"] }],
              "wmsProtectedLayers": "challenge",
              "attributeRules": [{ "name": "r1", "scriptExpression": "$feature.a > 0" }]
            }
            """;
        const string changedWms = """
            {
              "servicePathAliases": [{ "tenant": "t1", "folderName": "f", "publicName": "roads", "targetFacetIds": ["svc-internal"] }],
              "wmsProtectedLayers": "hide",
              "attributeRules": [{ "name": "r1", "scriptExpression": "$feature.a > 0" }]
            }
            """;
        const string changedRule = """
            {
              "servicePathAliases": [{ "tenant": "t1", "folderName": "f", "publicName": "roads", "targetFacetIds": ["svc-internal"] }],
              "wmsProtectedLayers": "challenge",
              "attributeRules": [{ "name": "r1", "scriptExpression": "true" }]
            }
            """;

        CatalogAccessSettings.Match(prior, retargetedAlias).Should().BeFalse();
        CatalogAccessSettings.Match(prior, changedWms).Should().BeFalse();
        CatalogAccessSettings.Match(prior, changedRule).Should().BeFalse();
        CatalogAccessSettings.Match(prior, prior).Should().BeTrue();
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData("[secret] = @p0")]
    [InlineData("attributes #>> '{secret}' = @p0")]
    [InlineData("attributes #> '{outer,secret}' = @p0")]
    [InlineData("UPPER(secret) LIKE @p0")]
    [InlineData("@p0 = secret")]
    [InlineData("COALESCE(secret, @p0) = @p1")]
    [InlineData("`secret` = @p0")]
    public void CEQ07_FeatureQuerySecurity_RejectsAllMaskedFieldFormsInSqlFilter(string sql)
    {
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment(sql, ["x"]),
            EnforcedMaskedFields = ["secret"],
        };

        var act = () => FeatureQuerySecurity.Validate(query);
        act.Should().Throw<MaskedFieldReferenceException>();
    }

    [UnitTest]
    public void CEQ07_FeatureQuerySecurity_IgnoresSqlFunctionAndCastTypeNamesMatchingMaskedField()
    {
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("LOWER(attributes->>'name')::text = @p0", ["alice"]),
            EnforcedMaskedFields = ["lower", "text"],
        };

        var act = () => FeatureQuerySecurity.Validate(query);
        act.Should().NotThrow();
    }

    [UnitTest]
    public void CEQ07_FeatureQuerySecurity_AllowsStringLiteralMatchingMaskedFieldName()
    {
        var query = new FeatureQuery
        {
            SqlFilter = new SqlFragment("status = 'secret' AND public_col = @p0", ["ok"]),
            EnforcedMaskedFields = ["secret"],
        };

        var act = () => FeatureQuerySecurity.Validate(query);
        act.Should().NotThrow();
    }

    [UnitTest]
    public async Task CEQ08_FeatureProviderQueryRouter_FailsClosedWhenNonEmptyConnectionIdIsMissing()
    {
        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadOnlyAnalytical);

        var connectionRegistry = Substitute.For<ISecureConnectionRegistry>();
        var providerRegistry = new FeatureDataProviderRegistry([postgisProvider]);
        var router = new FeatureProviderQueryRouter(connectionRegistry, providerRegistry);

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-ext", Name = "ext" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [],
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-ext", Name = "ext" },
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "sb-ext", Name = "sb-ext" },
            ResourceId = "res-ext",
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "public.ext_table",
            StorageLayerId = 5,
            ConnectionId = "conn-external-missing",
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-ext", Name = "pub-ext" },
            ServiceId = "svc-ext",
            ResourceId = "res-ext",
            StorageBindingId = "sb-ext",
        };
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            Services = [service],
            Resources = [resource],
            StorageBindings = [binding],
            Publications = [publication],
            Connections = [],
        }, "etag-1", DateTimeOffset.UtcNow);

        var resolvedProvider = await router.TryResolveProviderAsync(snapshot, binding, CancellationToken.None);
        resolvedProvider.Should().BeNull("missing external ConnectionId must not silently fall back to postgis");

        var resolveBindingAct = () => router.ResolveBindingAsync(
            snapshot,
            service,
            resource,
            publication,
            storageLayerId: 5,
            FeatureProviderReadOperation.Query,
            CancellationToken.None);
        await resolveBindingAct.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*conn-external-missing*");
    }

    [UnitTest]
    public void CEQ09_EditProcessor_HasGlobalIdsOrderedValidationAndGlobalIdRequiresAttributes()
    {
        var processor = new EditProcessor(NullLogger<EditProcessor>.Instance);
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-edit", Name = "edit" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "globalid", Type = MetadataV2FieldType.Uuid, Nullable = false },
                new MetadataV2Field { Name = "title", Type = MetadataV2FieldType.String, Nullable = false },
            ],
            Editing = new MetadataV2ObjectEditing { GlobalIdField = "globalid" },
        };

        // 1. HasGlobalIds must inspect Updates even when Creates is non-empty without GlobalIds.
        var mixedRequest = new UnifiedEditRequest
        {
            Creates = [new EditFeature { Attributes = ImmutableDictionary<string, object?>.Empty.Add("title", "new") }],
            Updates = [new EditFeature { ObjectId = 7, GlobalId = Guid.NewGuid().ToString("B"), Attributes = ImmutableDictionary<string, object?>.Empty.Add("title", "upd") }],
        };
        var batch = processor.ToFeatureEditBatch(mixedRequest, resource);
        batch.UseGlobalIds.Should().BeTrue();

        // 2. ValidateOrderedOperations must reject missing required fields on Create and ObjectId <= 0 on Update.
        var missingAttrOp = new UnifiedEditRequest
        {
            Operations = [UnifiedEditOperation.Create(new EditFeature { Attributes = ImmutableDictionary<string, object?>.Empty })],
        };
        processor.ValidateEdit(missingAttrOp, resource).IsValid.Should().BeFalse();

        var invalidOidOp = new UnifiedEditRequest
        {
            Operations = [UnifiedEditOperation.Update(new EditFeature { ObjectId = 0, Attributes = ImmutableDictionary<string, object?>.Empty })],
        };
        processor.ValidateEdit(invalidOidOp, resource).IsValid.Should().BeFalse();

        // 3. RequiresAttributes must exclude server-stamped GlobalIdField (so GlobalID-only non-nullable schema allows empty create attributes).
        var globalIdOnlyResource = resource with
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "globalid", Type = MetadataV2FieldType.Uuid, Nullable = false },
                new MetadataV2Field { Name = "notes", Type = MetadataV2FieldType.String, Nullable = true },
            ],
        };
        EditProcessor.DescribeCreateAttributeRejection(globalIdOnlyResource, null).Should().BeNull();
    }

    [UnitTest]
    public void CORE07_TileDecompressor_AcceptsExactCeilingPayloadForDeflateAndLzw()
    {
        // Exact 4096-byte payload matching ArrayPool bucket size and maxDecompressedBytes ceiling.
        var payload = new byte[4096];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        byte[] zlibCompressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(payload, 0, payload.Length);
            }

            zlibCompressed = ms.ToArray();
        }

        var (decompressedDeflate, _) = TileDecompressor.Decompress(zlibCompressed, "DEFLATE", maxDecompressedBytes: payload.Length);
        decompressedDeflate.Should().Equal(payload);

        var bombAct = () => TileDecompressor.Decompress(zlibCompressed, "DEFLATE", maxDecompressedBytes: payload.Length - 1);
        bombAct.Should().Throw<InvalidDataException>();

        // LZW exact-ceiling test: encode "AB" using 9-bit TIFF LZW codes (Clear=256, 'A'=65, 'B'=66, EOI=257).
        var lzwTwoBytes = EncodeLzw9Bit(256, 65, 66, 257);
        var (decompressedLzw, _) = TileDecompressor.Decompress(lzwTwoBytes, "LZW", maxDecompressedBytes: 2);
        decompressedLzw.Should().Equal((byte)'A', (byte)'B');

        var lzwOverAct = () => TileDecompressor.Decompress(lzwTwoBytes, "LZW", maxDecompressedBytes: 1);
        lzwOverAct.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    public void CORE08_QueryProcessor_BuildCacheKeyDistinguishesGeometryWkbValueListsAndHavingParams()
    {
        var processor = new QueryProcessor(
            Substitute.For<IFilterExpressionTranslator>(),
            Substitute.For<IFeatureReader>(),
            NullLogger<QueryProcessor>.Instance);

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-cache", Name = "cache" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [],
        };

        var pt1 = BuildWkbPoint(0, 0);
        var pt2 = BuildWkbPoint(99, 99);
        var qSpatial1 = new UnifiedQuery
        {
            Filter = QueryFilter.FromExpression(new SpatialPredicate(
                SpatialOperator.Intersects,
                new PropertyReference("geom"),
                new GeometryLiteral(pt1, 4326, "wkb"))),
        };
        var qSpatial2 = qSpatial1 with
        {
            Filter = QueryFilter.FromExpression(new SpatialPredicate(
                SpatialOperator.Intersects,
                new PropertyReference("geom"),
                new GeometryLiteral(pt2, 4326, "wkb"))),
        };
        processor.BuildCacheKey(qSpatial1, resource, "ogc")
            .Should().NotBe(processor.BuildCacheKey(qSpatial2, resource, "ogc"));

        var qIn1 = new UnifiedQuery
        {
            Filter = QueryFilter.FromExpression(new BinaryExpression(
                new PropertyReference("code"),
                BinaryOperator.In,
                new ValueList([new Literal("A", LiteralType.Text)]))),
        };
        var qIn2 = qIn1 with
        {
            Filter = QueryFilter.FromExpression(new BinaryExpression(
                new PropertyReference("code"),
                BinaryOperator.In,
                new ValueList([new Literal("B", LiteralType.Text)]))),
        };
        processor.BuildCacheKey(qIn1, resource, "ogc")
            .Should().NotBe(processor.BuildCacheKey(qIn2, resource, "ogc"));

        var qHaving1 = new UnifiedQuery
        {
            Aggregation = new QueryAggregation
            {
                HavingFilter = QueryFilter.FromSql(new SqlFragment("COUNT(*) > @p0", [10])),
            },
        };
        var qHaving2 = qHaving1 with
        {
            Aggregation = new QueryAggregation
            {
                HavingFilter = QueryFilter.FromSql(new SqlFragment("COUNT(*) > @p0", [500])),
            },
        };
        processor.BuildCacheKey(qHaving1, resource, "ogc")
            .Should().NotBe(processor.BuildCacheKey(qHaving2, resource, "ogc"));
    }

    [UnitTest]
    public void CORE09_FilterExpressionNormalizer_CoercesLiteralsInNotInValueList()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-notin", Name = "notin" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [new MetadataV2Field { Name = "status_code", Type = MetadataV2FieldType.Integer }],
        };

        var expr = new BinaryExpression(
            new PropertyReference("status_code"),
            BinaryOperator.NotIn,
            new ValueList([new Literal("42", LiteralType.Text), new Literal("99", LiteralType.Text)]));

        var normalized = (BinaryExpression)FilterExpressionNormalizer.Normalize(expr, resource);
        var values = ((ValueList)normalized.Right).Values.Cast<Literal>().ToArray();
        values.Should().AllSatisfy(lit => lit.Type.Should().Be(LiteralType.Number));
        values.Select(lit => lit.Value).Should().Equal(42, 99);
    }

    [UnitTest]
    public void CORE12_SqlLikePattern_MatchesNewlinesAndRejectsTrailingNewlineBypass()
    {
        SqlLikePattern.IsMatch("line1\nline2", "line1%line2").Should().BeTrue("% must match across newline");
        SqlLikePattern.IsMatch("a\nb", "a_b").Should().BeTrue("_ must match newline");
        SqlLikePattern.IsMatch("abc\n", "abc").Should().BeFalse("$ must not match before trailing newline (use \\z)");
        SqlLikePattern.IsMatch("abc", "abc").Should().BeTrue();
    }

    [UnitTest]
    public void AI06_FeatureDataProviderRegistry_SkipsBlankNamesAndRejectsProviderShadowing()
    {
        var builtInPostgis = Substitute.For<IFeatureDataProvider>();
        builtInPostgis.ProviderName.Returns(DataProviderNames.Postgis);

        var blankProvider = Substitute.For<IFeatureDataProvider>();
        blankProvider.ProviderName.Returns("   ");

        // Null/blank provider names must be ignored rather than normalizing to "postgis".
        var registry = new FeatureDataProviderRegistry([builtInPostgis, null!, blankProvider]);
        registry.TryGetProvider(DataProviderNames.Postgis, out var resolved).Should().BeTrue();
        resolved.Should().BeSameAs(builtInPostgis);
        registry.TryGetProvider(DataProviderNames.PostgreSql, out var pgResolved).Should().BeTrue();
        pgResolved.Should().BeSameAs(builtInPostgis);

        // A second distinct provider attempting to shadow an existing built-in provider (or its alias) must throw.
        var roguePostgis = Substitute.For<IFeatureDataProvider>();
        roguePostgis.ProviderName.Returns(DataProviderNames.PostgreSql);

        var shadowAct = () => new FeatureDataProviderRegistry([builtInPostgis, roguePostgis]);
        shadowAct.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }

    private static byte[] BuildWkbPoint(double x, double y)
    {
        var wkb = new byte[21];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1, 4), 1u);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5, 8), x);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13, 8), y);
        return wkb;
    }

    private static byte[] EncodeLzw9Bit(params int[] codes)
    {
        var output = new List<byte>();
        uint buffer = 0;
        var bitCount = 0;
        foreach (var code in codes)
        {
            buffer = (buffer << 9) | (uint)(code & 0x1FF);
            bitCount += 9;
            while (bitCount >= 8)
            {
                bitCount -= 8;
                output.Add((byte)((buffer >> bitCount) & 0xFF));
            }
        }

        if (bitCount > 0)
        {
            output.Add((byte)((buffer << (8 - bitCount)) & 0xFF));
        }

        return output.ToArray();
    }

    private sealed class StaticMetadataV2GraphProvider(MetadataV2Graph graph) : IMetadataV2GraphProvider
    {
        private readonly MetadataV2GraphSnapshot _snapshot = new(graph, "etag-static", DateTimeOffset.UtcNow);

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(revision == _snapshot.Graph.Revision ? _snapshot : null);
    }
}
