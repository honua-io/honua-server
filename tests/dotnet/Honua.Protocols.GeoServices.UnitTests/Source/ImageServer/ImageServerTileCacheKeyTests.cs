// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public class ImageServerTileCacheKeyTests
{
    private static readonly RasterInfo[] Rasters = new[]
    {
        new RasterInfo
        {
            Id = 100,
            LayerId = 7,
            Name = "r",
            Width = 256,
            Height = 256,
            BandCount = 1,
            PixelType = "8BUI",
            Srid = 4326,
            GeoTransform = [-180, 1.40625, 0, 90, 0, -0.703125],
            Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
            CreatedAt = DateTimeOffset.UnixEpoch,
        },
    };

    private static string Build(
        string tileMatrixSetId = "WebMercatorQuad",
        string styleId = "default",
        string tenantAuthKey = "",
        string publicationId = "publication-7",
        int layerId = 7,
        RasterFormat format = RasterFormat.PNG,
        DateTimeOffset? timestamp = null,
        DateTimeOffset? timeStart = null,
        IReadOnlyList<RasterInfo>? rasters = null,
        int level = 3,
        int row = 2,
        int col = 1,
        RasterTileWindow? window = null)
        => ImageServerTileCacheKey.Build(
            storageOptions: null,
            metadataEtag: "etag-1",
            publicationId: publicationId,
            layerId: layerId,
            tileMatrixSetId: tileMatrixSetId,
            styleId: styleId,
            tenantAuthKey: tenantAuthKey,
            selectedRasters: rasters ?? Rasters,
            mergeStrategy: RasterMergeStrategy.Newest,
            timestamp: timestamp,
            timeStart: timeStart,
            mosaicRule: string.Empty,
            rasterFormat: format,
            level: level,
            row: row,
            col: col,
            window: window);

    private static string BuildWithRenderSpec(RasterFormat format, string? renderSpecHash)
        => ImageServerTileCacheKey.Build(new ImageServerTileCacheKeyRequest
        {
            MetadataEtag = "etag-1",
            PublicationId = "publication-7",
            LayerId = 7,
            TileMatrixSetId = "WebMercatorQuad",
            StyleId = "default",
            TenantAuthKey = string.Empty,
            SelectedRasters = Rasters,
            MergeStrategy = RasterMergeStrategy.Newest,
            MosaicRule = string.Empty,
            RasterFormat = format,
            Level = 3,
            Row = 2,
            Col = 1,
            RenderSpecHash = renderSpecHash,
        });

    [UnitTest]
    public void Build_IsDeterministic_ForIdenticalInputs()
    {
        Build().Should().Be(Build());
    }

    [UnitTest]
    public void Build_NumericPngOpacity_SeparatesLegacyPngObjectsAndRetainsTiffIdentity()
    {
        // Frozen v1 behavior hashes for this fixture, before the PNG opacity repair.
        // Retained old PNG objects must never supply a new-renderer response.
        Build(format: RasterFormat.PNG).Should().NotContain("/81b42ae18cc41ea2/");
        Build(format: RasterFormat.TIFF).Should().Contain("/544a4e5a8d05f5b9/");
    }

    [UnitTest]
    public void Build_VariesByTileMatrixSet()
    {
        Build(tileMatrixSetId: "WebMercatorQuad").Should().NotBe(Build(tileMatrixSetId: "WorldCRS84Quad"));
    }

    [UnitTest]
    public void Build_VariesByStyle()
    {
        Build(styleId: "default").Should().NotBe(Build(styleId: "night"));
    }

    [UnitTest]
    public void Build_VariesByFormat()
    {
        Build(format: RasterFormat.PNG).Should().NotBe(Build(format: RasterFormat.JPEG));
    }

    [UnitTest]
    public void Build_VariesByTime()
    {
        Build(timestamp: null)
            .Should().NotBe(Build(timestamp: DateTimeOffset.Parse("2020-06-01T00:00:00Z", CultureInfo.InvariantCulture)));
    }

    [UnitTest]
    public void Build_VariesByTimeExtentStart()
    {
        // A GSR start,end extent shares its end with an instant request, so the start bound
        // must partition the key or the two windows would serve each other's cached tiles.
        var end = DateTimeOffset.Parse("2020-06-01T00:00:00Z", CultureInfo.InvariantCulture);
        var start = DateTimeOffset.Parse("2020-01-01T00:00:00Z", CultureInfo.InvariantCulture);

        Build(timestamp: end).Should().NotBe(Build(timestamp: end, timeStart: start));
        Build(timestamp: null).Should().NotBe(Build(timestamp: null, timeStart: start));
    }

    [UnitTest]
    public void Build_VariesByTenantAuthIdentity()
    {
        Build(tenantAuthKey: string.Empty).Should().NotBe(Build(tenantAuthKey: "tenant-a|user-1"));
        Build(tenantAuthKey: "tenant-a|user-1").Should().NotBe(Build(tenantAuthKey: "tenant-b|user-2"));
    }

    [UnitTest]
    public void Build_VariesByLayerIdentity()
    {
        // Publication id, layer index, and the participating raster set are all part of the layer
        // identity.
        Build(publicationId: "publication-a").Should().NotBe(Build(publicationId: "publication-b"));
        Build(publicationId: "Publication A").Should().Contain(
            $"/v2/{TileCachePublicationScope.Create("Publication A")}/7/");
        Build(layerId: 7).Should().NotBe(Build(layerId: 8));

        var otherRasters = new[] { Rasters[0] with { Id = 999 } };
        Build(rasters: Rasters).Should().NotBe(Build(rasters: otherRasters));
    }

    [UnitTest]
    public void Build_VariesByTileCoordinates()
    {
        Build(level: 3, row: 2, col: 1).Should().NotBe(Build(level: 4, row: 2, col: 1));
        Build(level: 3, row: 2, col: 1).Should().NotBe(Build(level: 3, row: 3, col: 1));
        Build(level: 3, row: 2, col: 1).Should().NotBe(Build(level: 3, row: 2, col: 2));
    }

    [UnitTest]
    public void Build_VariesByGridDefinition()
    {
        var original = new RasterTileWindow
        {
            MinX = -180,
            MinY = -90,
            MaxX = 0,
            MaxY = 90,
            Srid = 4326,
            TileWidth = 256,
            TileHeight = 256
        };
        var reconfigured = original with { MinX = -200 };

        Build(tileMatrixSetId: "custom", window: original)
            .Should().NotBe(Build(tileMatrixSetId: "custom", window: reconfigured));
    }

    // Protects existing cached ImageServer tiles for default render specs.
    // Fails when a null or blank renderSpecHash alters the cache key hash.
    // Does not cover HTTP handler renderSpec forwarding.
    [UnitTest]
    public void Build_WithNullOrBlankRenderSpecHash_PreservesExistingKey()
    {
        var baseline = Build(format: RasterFormat.TIFF);
        baseline.Should().Contain("/544a4e5a8d05f5b9/");
        BuildWithRenderSpec(RasterFormat.TIFF, renderSpecHash: null).Should().Be(baseline);
        BuildWithRenderSpec(RasterFormat.TIFF, renderSpecHash: "   ").Should().Be(baseline);
    }

    // Protects distinct RasterRenderSpec hashes from colliding in the ImageServer tile cache.
    // Fails when distinct or present vs absent renderSpecHash produces the same cache key.
    // Does not cover Zarr or OGC Tiles cache integration.
    [UnitTest]
    public void Build_WithDifferentRenderSpecHashes_ProducesDistinctKeys()
    {
        var defaultKey = Build(format: RasterFormat.PNG);
        var viridisKey = BuildWithRenderSpec(RasterFormat.PNG, "abc123");
        var magmaKey = BuildWithRenderSpec(RasterFormat.PNG, "def456");
        var upperViridisKey = BuildWithRenderSpec(RasterFormat.PNG, " ABC123 ");

        viridisKey.Should().NotBe(defaultKey);
        viridisKey.Should().NotBe(magmaKey);
        upperViridisKey.Should().Be(viridisKey);
    }

    [UnitTest]
    public void Build_WithAcquisitionOldestOrdering_SeparatesLegacyCachedTileKey()
    {
        const string rule = "{\"mosaicMethod\":\"esriMosaicAttribute\",\"sortField\":\"AcquisitionDate\",\"ascending\":true}";
        var baseRequest = new ImageServerTileCacheKeyRequest
        {
            MetadataEtag = "etag-1",
            PublicationId = "publication-7",
            LayerId = 7,
            TileMatrixSetId = "WebMercatorQuad",
            StyleId = "default",
            TenantAuthKey = string.Empty,
            SelectedRasters = Rasters,
            MergeStrategy = RasterMergeStrategy.Newest,
            MosaicRule = rule,
            RasterFormat = RasterFormat.PNG,
            Level = 3,
            Row = 2,
            Col = 1,
        };
        ImageServerTileCacheKey.Build(baseRequest with { MosaicOrdering = RasterMosaicOrdering.AcquisitionOldest })
            .Should().NotBe(ImageServerTileCacheKey.Build(baseRequest));
    }

    [UnitTest]
    public void ResolveTenantAuthKey_VariesByAnonymousTenant()
    {
        ResolveTenantAuthKey("tenant-a").Should().NotBe(ResolveTenantAuthKey("tenant-b"));
    }

    [UnitTest]
    public void ResolveTenantAuthKey_VariesByAuthenticatedPrincipal()
    {
        ResolveTenantAuthKey("tenant-a", "user-1")
            .Should().NotBe(ResolveTenantAuthKey("tenant-a", "user-2"));
    }

    // protects=schema-per-tenant raster tile cache isolation; fails_when=two active schemas share an ImageServer tile cache key; no_claim=database query execution.
    [UnitTest]
    public void ResolveTenantAuthKey_VariesByActiveSchema_EvenWhenAnonymous()
    {
        var schemaA = ResolveTenantAuthKey(new TenantAuthKeyInput { TenantId = "tenant-a", ActiveSchema = "tenant_a" });
        var schemaB = ResolveTenantAuthKey(new TenantAuthKeyInput { TenantId = "tenant-a", ActiveSchema = "tenant_b" });
        var defaultSchema = ResolveTenantAuthKey(new TenantAuthKeyInput { TenantId = "tenant-a" });

        schemaA.Should().NotBe(schemaB);
        schemaA.Should().NotBe(defaultSchema);
        Build(tenantAuthKey: schemaA).Should().NotBe(Build(tenantAuthKey: schemaB));
    }

    // protects=cross-IdP OIDC/SAML subject isolation in ImageServer tile cache; fails_when=distinct issuers with identical sub collide; no_claim=JWT signature validation.
    [UnitTest]
    public void ResolveTenantAuthKey_VariesByIssuer_WhenSubjectMatches()
    {
        var idpA = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "1001"), new Claim("iss", "https://idp-a.example")]
        });
        var idpB = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "1001"), new Claim("iss", "https://idp-b.example")]
        });

        idpA.Should().NotBe(idpB);
        Build(tenantAuthKey: idpA).Should().NotBe(Build(tenantAuthKey: idpB));
    }

    // protects=managed API key tile cache isolation when keys share default display names; fails_when=distinct api_key_id values collide; no_claim=API key authentication handler.
    [UnitTest]
    public void ResolveTenantAuthKey_VariesByApiKeyId_WhenDisplayNameMatches()
    {
        var keyA = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            AuthenticationType = "ApiKey",
            Claims = [new Claim(ClaimTypes.Name, "scoped-api-key"), new Claim("api_key_id", "11111111-1111-1111-1111-111111111111")]
        });
        var keyB = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            AuthenticationType = "ApiKey",
            Claims = [new Claim(ClaimTypes.Name, "scoped-api-key"), new Claim("api_key_id", "22222222-2222-2222-2222-222222222222")]
        });

        keyA.Should().NotBe(keyB);
        Build(tenantAuthKey: keyA).Should().NotBe(Build(tenantAuthKey: keyB));
    }

    // protects=role-partitioned ImageServer tile cache keys against delimiter collision; fails_when=distinct role sets or comma-containing roles share a key; no_claim=RBAC policy evaluation.
    [UnitTest]
    public void ResolveTenantAuthKey_VariesByRoles_AndPreventsDelimiterCollision()
    {
        var combinedRole = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Role, "a,b")]
        });
        var splitRoles = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Role, "a"), new Claim(ClaimTypes.Role, "b")]
        });
        var reorderedSplitRoles = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim("roles", "b"), new Claim("role", "a")]
        });

        combinedRole.Should().NotBe(splitRoles);
        splitRoles.Should().Be(reorderedSplitRoles);
    }

    // protects=permission, scope, and group claim partitioning in ImageServer tile cache; fails_when=same principal with different permissions or groups collides; no_claim=access policy storage.
    [UnitTest]
    public void ResolveTenantAuthKey_VariesByPermissionsAndGroups()
    {
        var permA = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim("permission", "layer:1:read")]
        });
        var permB = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim("permission", "layer:2:read")]
        });
        var groupA = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim("groups", "gis-editors")]
        });
        var groupB = ResolveTenantAuthKey(new TenantAuthKeyInput
        {
            TenantId = "tenant-a",
            Claims = [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim("groups", "gis-viewers")]
        });

        permA.Should().NotBe(permB);
        groupA.Should().NotBe(groupB);
    }

    private sealed record TenantAuthKeyInput
    {
        public required string TenantId { get; init; }
        public string? PrincipalId { get; init; }
        public string? ActiveSchema { get; init; }
        public string AuthenticationType { get; init; } = "test";
        public Claim[]? Claims { get; init; }
    }

    private static string ResolveTenantAuthKey(string tenantId, string? principalId = null)
        => ResolveTenantAuthKey(new TenantAuthKeyInput { TenantId = tenantId, PrincipalId = principalId });

    private static string ResolveTenantAuthKey(TenantAuthKeyInput input)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(input.TenantId);
        var serviceCollection = new ServiceCollection()
            .AddSingleton(tenantContext);
        if (input.ActiveSchema is not null)
        {
            var schemaContext = Substitute.For<ISchemaContext>();
            schemaContext.CurrentSchema.Returns(input.ActiveSchema);
            serviceCollection.AddSingleton(schemaContext);
        }

        using var services = serviceCollection.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        if (input.Claims is not null)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(input.Claims, authenticationType: input.AuthenticationType));
        }
        else if (input.PrincipalId is not null)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, input.PrincipalId)],
                authenticationType: input.AuthenticationType));
        }

        return ImageServerTileHandler.ResolveTenantAuthKey(context);
    }
}
