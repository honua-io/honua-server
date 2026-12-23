// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Protocols.Ogc.Api.Coverages.Services;
using Honua.Server.Features.Protocols.Zarr;
using Honua.Server.Features.Protocols.Zarr.Models;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

public sealed class ZarrTilePlanExplainTests
{
    [UnitTest]
    public void SelectStore_MultiStore_DefaultsDeterministicallyAndHonorsExplicitStoreId()
    {
        var second = NewRegistration(id: 20, ZarrFormatVersion.V3);
        var first = NewRegistration(id: 10, ZarrFormatVersion.V2);
        var unscanned = NewRegistration(id: 5, ZarrFormatVersion.V2) with { Metadata = null };

        var defaultSelection = ZarrTilePlanBuilder.SelectStore([second, unscanned, first], explicitStoreId: null);
        defaultSelection.Selected!.Id.Should().Be(10);
        defaultSelection.Selection.StoreId.Should().Be("10");
        defaultSelection.Selection.ZarrFormat.Should().Be("v2");
        defaultSelection.Selection.SelectionReason.Should().Be("default-primary");
        defaultSelection.Selection.CandidateStoreIds.Should().Equal("10", "20");

        var explicitSelection = ZarrTilePlanBuilder.SelectStore([second, first], explicitStoreId: "20");
        explicitSelection.Selected!.Id.Should().Be(20);
        explicitSelection.Selection.StoreId.Should().Be("20");
        explicitSelection.Selection.ZarrFormat.Should().Be("v3");
        explicitSelection.Selection.SelectionReason.Should().Be("explicit-store-id");

        var unknownSelection = ZarrTilePlanBuilder.SelectStore([second, first], explicitStoreId: "999");
        unknownSelection.Selected.Should().BeNull();
        unknownSelection.Selection.SelectionReason.Should().Be("unresolved");
        unknownSelection.Refusal!.Code.Should().Be("not_found");
    }

    [UnitTest]
    public async Task DefaultStoreSelection_NewestFirstStoreListing_MatchesAcrossTilePlanResolverAndCoverages()
    {
        var newest = NewRegistration(id: 20, ZarrFormatVersion.V3);
        var oldest = NewRegistration(id: 10, ZarrFormatVersion.V2);
        var store = Substitute.For<IZarrStore>();
        store.ListByLayerAsync(42, Arg.Any<CancellationToken>()).Returns([newest, oldest]);
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);

        var tilePlanSelected = ZarrTilePlanBuilder.SelectStore([newest, oldest], explicitStoreId: null).Selected;
        var resolverSelected = await ZarrServableRegistrationResolver.ResolveAsync(
            store, [reader], layerId: 42, CancellationToken.None);
        var coverageService = new ZarrCoverageService(
            store, new ZarrSubsetReader(), [reader], NullLogger<ZarrCoverageService>.Instance);
        var coverageSelected = await coverageService.FindServableRegistrationAsync(42, CancellationToken.None);

        tilePlanSelected!.Id.Should().Be(10);
        resolverSelected.Registration!.Id.Should().Be(tilePlanSelected.Id);
        coverageSelected!.Id.Should().Be(tilePlanSelected.Id);
    }

    [UnitTest]
    public void BuildPlan_ValidTileAndWindow_EmitsSchemaCompliantPayloadWithoutStorageSecrets()
    {
        var registration = NewRegistration(id: 7, ZarrFormatVersion.V2);
        var resolution = ZarrTilePlanBuilder.SelectStore([registration], explicitStoreId: null);
        var request = new ZarrPlanRequestDescriptor
        {
            LayerId = "42",
            RequestKind = "tile",
            Tile = new ZarrPlanTileTarget { TileMatrixSetId = "WorldCRS84Quad", Z = 0, X = 0, Y = 0 },
            Variable = "temperature",
        };

        var plan = ZarrTilePlanBuilder.BuildPlan(new ZarrPlanSliceInput
        {
            Request = request,
            StoreResolution = resolution,
            Bounds = new ZarrTileBounds(-180, -90, 0, 90),
            RequestedSrid = 4326,
            MaxOutputBytes = 4L * 1024 * 1024,
        });

        plan.Schema.Should().Be(ZarrTilePlanConstants.SchemaId);
        plan.Decision.Outcome.Should().Be("allow");
        plan.Decision.RefusalReasons.Should().BeEmpty();
        plan.StoreSelection.StoreId.Should().Be("7");
        plan.StoreSelection.SelectionReason.Should().Be("single-store");
        plan.Reads.Should().ContainSingle();
        plan.Reads[0].ChunkCount.Should().Be(1);
        plan.Totals.ChunkCount.Should().Be(plan.Reads[0].ChunkCount);
        plan.Totals.MaxChunks.Should().Be(4096);
        plan.Totals.MaxDecodedBytes.Should().Be(268_435_456);
        plan.Totals.MaxCompressedBytes.Should().Be(269_484_032);
        plan.Totals.MaxConcurrentReads.Should().Be(8);

        var json = JsonSerializer.Serialize(plan, ZarrJsonContext.Default.ZarrTilePlanResponse);
        json.Should().NotContain("secret-bucket");
        json.Should().NotContain("internal/prefix");
        json.Should().Contain("\"store_selection\"");
        json.Should().Contain("\"chunk_ranges\"");
    }

    [UnitTest]
    public void BuildPlan_CrsMismatchAndUnknownVariable_RefuseWithStructuredCodes()
    {
        var registration = NewRegistration(id: 7, ZarrFormatVersion.V2);
        var resolution = ZarrTilePlanBuilder.SelectStore([registration], explicitStoreId: null);
        var request = new ZarrPlanRequestDescriptor
        {
            LayerId = "42",
            RequestKind = "window",
            Window = new ZarrPlanWindowTarget { Bbox = [-10, -10, 10, 10], Crs = "EPSG:3857" },
            Variable = "temperature",
        };

        var crsRefusal = ZarrTilePlanBuilder.BuildPlan(new ZarrPlanSliceInput
        {
            Request = request,
            StoreResolution = resolution,
            Bounds = new ZarrTileBounds(-10, -10, 10, 10),
            RequestedSrid = 3857,
            MaxOutputBytes = ZarrTilePlanConstants.MaxDecodedBytes,
        });
        crsRefusal.Decision.Outcome.Should().Be("refuse");
        crsRefusal.Decision.RefusalReasons.Should().ContainSingle(r => r.Code == "crs_mismatch");
        crsRefusal.Reads.Should().BeEmpty();

        var missingVar = ZarrTilePlanBuilder.BuildPlan(new ZarrPlanSliceInput
        {
            Request = request with { Variable = "does_not_exist" },
            StoreResolution = resolution,
            Bounds = new ZarrTileBounds(-10, -10, 10, 10),
            RequestedSrid = 4326,
            MaxOutputBytes = ZarrTilePlanConstants.MaxDecodedBytes,
        });
        missingVar.Decision.Outcome.Should().Be("refuse");
        missingVar.Decision.RefusalReasons.Should().ContainSingle(r => r.Code == "variable_not_found");
    }

    [UnitTest]
    public void BuildPlan_TileChunkExceedsTileSubsetLimit_RefusesUsingCanonicalValidation()
    {
        var baseReg = NewRegistration(id: 7, ZarrFormatVersion.V2);
        var oversizedChunk = new ZarrArrayMetadata(
            Name: "temperature",
            ZarrFormat: ZarrFormatVersion.V2,
            RelativePath: "temperature",
            Shape: [4096, 4096],
            Chunks: [2048, 4096],
            DataType: "<f4",
            Order: "C",
            Compressor: null,
            FillValue: null,
            DimensionNames: ["y", "x"],
            ChunkKeyEncoding: ZarrChunkKeyEncoding.V2);
        var registration = baseReg with { Metadata = baseReg.Metadata! with { Arrays = [oversizedChunk] } };
        var resolution = ZarrTilePlanBuilder.SelectStore([registration], explicitStoreId: null);
        var request = new ZarrPlanRequestDescriptor
        {
            LayerId = "42",
            RequestKind = "tile",
            Tile = new ZarrPlanTileTarget { TileMatrixSetId = "WorldCRS84Quad", Z = 10, X = 0, Y = 0 },
            Variable = "temperature",
        };

        var plan = ZarrTilePlanBuilder.BuildPlan(new ZarrPlanSliceInput
        {
            Request = request,
            StoreResolution = resolution,
            Bounds = new ZarrTileBounds(-180, -90, -179.9, -89.9),
            RequestedSrid = 4326,
            MaxOutputBytes = 4L * 1024 * 1024,
            SubsetLimits = ZarrTileService.TileSubsetLimits,
        });

        plan.Decision.Outcome.Should().Be("refuse");
        plan.Decision.RefusalReasons.Should().ContainSingle(r =>
            r.Code == "decoded_byte_limit_exceeded" && r.Message.Contains("per-chunk cap", StringComparison.OrdinalIgnoreCase));
        plan.Reads.Should().BeEmpty();
    }

    private static ZarrRegistration NewRegistration(long id, ZarrFormatVersion format)
        => new()
        {
            Id = id,
            LayerId = 42,
            Name = $"store-{id}",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "secret-bucket",
            RootPath = "internal/prefix/data.zarr",
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = new ZarrStoreMetadata(
                ZarrFormat: format,
                Srid: 4326,
                Extent: new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
                Arrays:
                [
                    new ZarrArrayMetadata(
                        Name: "temperature",
                        ZarrFormat: format,
                        RelativePath: "temperature",
                        Shape: [64, 64],
                        Chunks: [64, 64],
                        DataType: "<f4",
                        Order: "C",
                        Compressor: null,
                        FillValue: null,
                        DimensionNames: ["y", "x"],
                        ChunkKeyEncoding: format == ZarrFormatVersion.V3 ? ZarrChunkKeyEncoding.V3Default : ZarrChunkKeyEncoding.V2),
                ],
                PrimaryVariable: "temperature",
                SpatialXDimension: "x",
                SpatialYDimension: "y",
                TemporalDimension: null),
        };
}
