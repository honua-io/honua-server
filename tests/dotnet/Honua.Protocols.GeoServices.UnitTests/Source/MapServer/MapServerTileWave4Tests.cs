// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection(MapServerTileGenerationCacheTestGroup.Name)]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerTileWave4Tests
{
    private static readonly object?[] CommaLeftParams = ["x,y", "z"];
    private static readonly object?[] CommaRightParams = ["x", "y,z"];
    private static readonly object?[] NullParam = [null];
    private static readonly object?[] NulCharParam = ["\0"];
    private static readonly object?[] EmptyParam = [""];
    private static readonly object?[] LiteralNParam = ["n"];
    private static readonly object?[] IntOneParam = [1];
    private static readonly object?[] LongOneParam = [1L];
    private static readonly object?[] DoubleOneParam = [1.0d];
    private static readonly object?[] DecimalOneParam = [1.0m];
    private static readonly object?[] StringOneParam = ["1"];
    private static readonly object?[] StringArrayAParam = [new[] { "a" }];
    private static readonly object?[] StringArrayBParam = [new[] { "b" }];
    private static readonly object?[] ByteArrayAParam = [new byte[] { 1, 2 }];
    private static readonly object?[] ByteArrayBParam = [new byte[] { 1, 3 }];
    private static readonly object?[] UnknownObjectParam = [new object()];
    private static readonly object?[] NestedUnknownParam = [new object[] { "ok", new object() }];
    private static readonly object?[] UtcDateParam = [new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)];
    private static readonly object?[] LocalDateParam = [new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local)];
    private static readonly object?[] PosZeroParam = [0.0d];
    private static readonly object?[] NegZeroParam = [-0.0d];

    [UnitTest]
    [Operation(Operations.Tile)]
    public void BuildMapServerTileCacheKey_DifferentTenantsSameMetadataSnapshot_ProducesDistinctKeys()
    {
        var tenantA = BuildKey(tenantId: "tenant_a", activeSchema: "public");
        var tenantB = BuildKey(tenantId: "tenant_b", activeSchema: "public");
        var unscoped = BuildKey(tenantId: null, activeSchema: "public");

        tenantA.Should().NotBe(tenantB);
        tenantA.Should().NotBe(unscoped);
        tenantB.Should().NotBe(unscoped);
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public void BuildMapServerTileCacheKey_DifferentActiveSchemasSameTenant_ProducesDistinctKeys()
    {
        var schemaA = BuildKey(tenantId: "shared", activeSchema: "tenant_a");
        var schemaB = BuildKey(tenantId: "shared", activeSchema: "tenant_b");
        var defaultSchema = BuildKey(tenantId: "shared", activeSchema: null);

        schemaA.Should().NotBe(schemaB);
        schemaA.Should().NotBe(defaultSchema);
        schemaB.Should().NotBe(defaultSchema);
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public void BuildMapServerTileCacheKey_SeparatorCharactersInTenantOrSchema_CannotCollide()
    {
        var injectedTenant = BuildKey(tenantId: "a|s:1:b", activeSchema: "");
        var splitPair = BuildKey(tenantId: "a", activeSchema: "b");
        var tenantOnly = BuildKey(tenantId: "a", activeSchema: "");
        var schemaOnly = BuildKey(tenantId: "", activeSchema: "a");

        new[] { injectedTenant, splitPair, tenantOnly, schemaOnly }
            .Distinct(StringComparer.Ordinal)
            .Should()
            .HaveCount(4);
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public void ResolveTileScope_ReadsTenantContextAndSchemaContext()
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant_a");
        var schemaContext = Substitute.For<ISchemaContext>();
        schemaContext.CurrentSchema.Returns("schema_a");

        using var services = new ServiceCollection()
            .AddSingleton(tenantContext)
            .AddSingleton(schemaContext)
            .BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services };

        var (tenantId, activeSchema) = MapServerEndpoints.ResolveTileScope(context);

        tenantId.Should().Be("tenant_a");
        activeSchema.Should().Be("schema_a");

        var ambient = new SchemaContext();
        try
        {
            ambient.CurrentSchema = "ambient_schema";
            var (_, ambientResolved) = MapServerEndpoints.ResolveTileScope(context);
            ambientResolved.Should().Be("ambient_schema");
        }
        finally
        {
            ambient.CurrentSchema = null;
        }
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task ResolveTileCacheGenerationAsync_PartitionsCacheByScopeKey()
    {
        MapServerEndpoints.ResetTileGenerationCacheForTests();
        var clock = new ManualTimeProvider();
        var storage = Substitute.For<ICloudFileStorage>();
        var options = new CloudStorageOptions { Enabled = true };
        var trackerA = Tracker(10);
        var trackerB = Tracker(99);
        var scopeA = new TileGenerationRequest(storage, options, trackerA)
        {
            TimeProvider = clock,
            ScopeKey = MapServerEndpoints.FormatTileScopePartitionKey("tenant_a", "tenant_a"),
            Logger = NullLogger.Instance
        };
        var scopeB = scopeA with { ScopeKey = MapServerEndpoints.FormatTileScopePartitionKey("tenant_b", "tenant_b") };

        var firstA = await CloudTileGenerationCache.ResolveAsync(
            scopeA with { ChangeTracker = trackerA }, CancellationToken.None);
        var firstB = await CloudTileGenerationCache.ResolveAsync(
            scopeB with { ChangeTracker = trackerB }, CancellationToken.None);
        var cachedA = await CloudTileGenerationCache.ResolveAsync(
            scopeA with { ChangeTracker = trackerB }, CancellationToken.None);
        var cachedB = await CloudTileGenerationCache.ResolveAsync(
            scopeB with { ChangeTracker = trackerA }, CancellationToken.None);

        firstA.Should().Be(10);
        firstB.Should().Be(99);
        cachedA.Should().Be(10);
        cachedB.Should().Be(99);
        await trackerA.Received(1).GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
        await trackerB.Received(1).GetCurrentGenerationAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task BuildTileRlsFingerprintAsync_LengthPrefixesValuesAndDistinguishesNull()
    {
        var layer = new MapServerEndpoints.TileLayerDescriptor(
            PublicLayerId: 0,
            StorageLayerId: 1,
            Resource: new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "Parcels" },
                Type = MetadataV2ObjectType.FeatureDataset
            });

        var commaLeft = await FingerprintAsync(layer, new SqlFragment("a = $1 AND b = $2", CommaLeftParams));
        var commaRight = await FingerprintAsync(layer, new SqlFragment("a = $1 AND b = $2", CommaRightParams));
        commaLeft.Should().NotBe(commaRight, "commas inside parameter values must not collide across parameters");

        var nullParam = await FingerprintAsync(layer, new SqlFragment("a = $1", NullParam));
        var nulCharParam = await FingerprintAsync(layer, new SqlFragment("a = $1", NulCharParam));
        var emptyParam = await FingerprintAsync(layer, new SqlFragment("a = $1", EmptyParam));
        var literalNParam = await FingerprintAsync(layer, new SqlFragment("a = $1", LiteralNParam));

        new[] { nullParam, nulCharParam, emptyParam, literalNParam }
            .Distinct(StringComparer.Ordinal)
            .Should()
            .HaveCount(4);

        var areaA = await FingerprintAsync(layer, new SqlFragment("ST_Intersects(geometry, ST_GeomFromWKB(@p0, @p1))", [new byte[] { 1 }, 4326]));
        var areaB = await FingerprintAsync(layer, new SqlFragment("ST_Intersects(geometry, ST_GeomFromWKB(@p0, @p1))", [new byte[] { 2 }, 4326]));
        var areaHex = await FingerprintAsync(layer, new SqlFragment("ST_Intersects(geometry, ST_GeomFromWKB(@p0, @p1))", ["01", 4326]));
        new[] { areaA, areaB, areaHex }
            .Distinct(StringComparer.Ordinal)
            .Should()
            .HaveCount(3, "WKB byte[] parameters must be encoded by value and type-tagged");
        nullParam.Should().HaveLength(64);
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public async Task BuildTileRlsFingerprintAsync_TypedValuesArraysAndUnknownObjects_FollowExactTextRule()
    {
        var layer = CreateLayer();
        var typedKeys = new[]
        {
            await FingerprintAsync(layer, new SqlFragment("a = $1", IntOneParam)),
            await FingerprintAsync(layer, new SqlFragment("a = $1", LongOneParam)),
            await FingerprintAsync(layer, new SqlFragment("a = $1", DoubleOneParam)),
            await FingerprintAsync(layer, new SqlFragment("a = $1", DecimalOneParam)),
            await FingerprintAsync(layer, new SqlFragment("a = $1", StringOneParam)),
        };
        typedKeys.Should().OnlyHaveUniqueItems();

        (await FingerprintAsync(layer, new SqlFragment("a = ANY($1)", StringArrayAParam)))
            .Should().NotBe(await FingerprintAsync(layer, new SqlFragment("a = ANY($1)", StringArrayBParam)));
        (await FingerprintAsync(layer, new SqlFragment("a = $1", ByteArrayAParam)))
            .Should().NotBe(await FingerprintAsync(layer, new SqlFragment("a = $1", ByteArrayBParam)));
        (await FingerprintAsync(layer, new SqlFragment("a = $1", UtcDateParam)))
            .Should().NotBe(await FingerprintAsync(layer, new SqlFragment("a = $1", LocalDateParam)));
        (await FingerprintAsync(layer, new SqlFragment("a = $1", PosZeroParam)))
            .Should().NotBe(await FingerprintAsync(layer, new SqlFragment("a = $1", NegZeroParam)));

        (await FingerprintAsync(layer, new SqlFragment("a = $1", UnknownObjectParam))).Should().BeNull();
        (await FingerprintAsync(layer, new SqlFragment("a = $1", NestedUnknownParam))).Should().BeNull();
    }

    private static MapServerEndpoints.TileLayerDescriptor CreateLayer()
        => new(
            PublicLayerId: 0,
            StorageLayerId: 1,
            Resource: new MetadataV2Object
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "Parcels" },
                Type = MetadataV2ObjectType.FeatureDataset
            });

    private static async Task<string?> FingerprintAsync(
        MapServerEndpoints.TileLayerDescriptor layer,
        SqlFragment fragment)
    {
        var source = Substitute.For<IRowLevelSecurityFilterSource>();
        source.ResolveAsync(layer.Resource, Arg.Any<CancellationToken>()).Returns(fragment);
        return await MapServerEndpoints.BuildTileRlsFingerprintAsync(source, [layer], CancellationToken.None);
    }

    private static IChangeTracker Tracker(long generation)
    {
        var tracker = Substitute.For<IChangeTracker>();
        tracker.GetCurrentGenerationAsync(Arg.Any<CancellationToken>()).Returns(generation);
        return tracker;
    }

    private static string BuildKey(string? tenantId, string? activeSchema)
    {
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph { Revision = 1, Environment = "test" },
            "etag-stable",
            DateTimeOffset.UnixEpoch);
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "Parcels" }
        };

        return MapServerEndpoints.BuildMapServerTileCacheKey(
            generation: 1,
            storageOptions: null,
            snapshot,
            serviceId: "parcels",
            service,
            renderLayers: [],
            serviceSrid: 3857,
            maxFeatures: 1000,
            rlsFingerprint: "rls",
            fieldMaskFingerprint: "mask",
            z: 4,
            y: 5,
            x: 6,
            tenantId: tenantId,
            activeSchema: activeSchema);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
