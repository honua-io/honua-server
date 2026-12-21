// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Server.Features.Protocols.Coverages.Multidimensional;
using Honua.Server.Features.Protocols.Coverages.Multidimensional.Models;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.Coverages.Multidimensional;

public sealed class MultidimensionalScanDocumentTests
{
    [UnitTest]
    public void BuildDocument_CompleteMetadata_ProducesVersionedDocumentWithoutOmissions()
    {
        var metadata = new MultidimensionalCoverageMetadata
        {
            Format = MultidimensionalCoverageFormat.NetCdf4,
            Srid = 4326,
            Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
            Resolution = (0.25, 0.25),
            Temporal = new TemporalExtent(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1), 24),
            Vertical = new VerticalExtent(0, 1000, 5, "m"),
            YAxisAscending = true,
            HasYAxisOrientation = true,
            Variables =
            [
                new MultidimensionalCoverageVariable(
                    Name: "temperature",
                    DataType: "float32",
                    Dimensions: [new("time", 24) { Axis = MultidimensionalAxisKind.Temporal }, new("y", 720) { Axis = MultidimensionalAxisKind.HorizontalY }, new("x", 1440) { Axis = MultidimensionalAxisKind.HorizontalX }],
                    ChunkLayout: new MultidimensionalChunkLayout([1, 180, 360], "zlib", ShuffleFilter: true),
                    Units: "K",
                    LongName: "Air temperature",
                    StandardName: "air_temperature",
                    NoData: -9999.0),
            ],
        };

        var doc = MultidimensionalScanDocumentBuilder.BuildDocument(metadata);

        doc.Should().NotBeNull();
        doc!.Schema.Should().Be(MultidimensionalScanDocument.SchemaId);
        doc.Srid.Should().Be(4326);
        doc.YAxisAscending.Should().BeTrue();
        doc.Omissions.Should().BeEmpty();
        doc.Variables.Should().ContainSingle();
        doc.Variables[0].FillValue.Should().Be(-9999.0);
        doc.Variables[0].ChunkLayout!.Compression.Should().Be("zlib");

        var json = JsonSerializer.Serialize(doc, MultidimensionalCoverageJsonContext.Default.MultidimensionalScanDocument);
        json.Should().Contain("honua.multidim-scan/v1");
    }

    [UnitTest]
    public void BuildDocument_IncompleteMetadata_RecordsTypedOmissions()
    {
        var metadata = new MultidimensionalCoverageMetadata
        {
            Format = MultidimensionalCoverageFormat.CloudOptimizedHdf5,
            Srid = 0,
            Extent = null,
            HasYAxisOrientation = false,
            Variables =
            [
                new MultidimensionalCoverageVariable(
                    Name: "band1",
                    DataType: "uint16",
                    Dimensions: [new("y", 64), new("x", 64)],
                    ChunkLayout: null,
                    Units: null,
                    LongName: null,
                    StandardName: null,
                    NoData: null),
            ],
        };

        var doc = MultidimensionalScanDocumentBuilder.BuildDocument(metadata);

        doc.Should().NotBeNull();
        doc!.Srid.Should().BeNull();
        doc.YAxisAscending.Should().BeNull();
        doc.Omissions.Select(o => o.Code).Should().BeEquivalentTo(
            "crs_missing",
            "extent_missing",
            "y_axis_orientation_unknown",
            "chunk_layout_unavailable");
    }

    [UnitTest]
    public void BuildDerivedLinks_UnresolvedService_OmitsServiceLinks()
    {
        var (registration, derived) = CreateDerivedPair();

        MultidimensionalScanDocumentBuilder.FindDerivedZarr(registration, [derived]).Should().BeSameAs(derived);

        var links = MultidimensionalScanDocumentBuilder.BuildDerivedLinks(registration, derived, serviceId: null);
        links!.ZarrStoreId.Should().Be(99);
        links.ZarrTilesTemplate.Should().Contain("storeId=99");
        links.ZarrPlanUrl.Should().Be("/api/v1/datacubes/42/plan?storeId=99");
        links.OgcCoveragesUrl.Should().Be("/ogc/coverages/collections/42/coverage");
        links.WcsUrl.Should().BeNull();
        links.ImageServerUrl.Should().BeNull();
    }

    [UnitTest]
    public void BuildDerivedLinks_ResolvedService_IncludesServiceLinks()
    {
        var (registration, derived) = CreateDerivedPair();

        var links = MultidimensionalScanDocumentBuilder.BuildDerivedLinks(registration, derived, serviceId: "climate-svc");
        links!.OgcCoveragesUrl.Should().Be("/ogc/coverages/collections/42/coverage");
        links.WcsUrl.Should().Be("/ogc/wcs/climate-svc");
        links.ImageServerUrl.Should().Be("/rest/services/climate-svc/ImageServer");
    }

    private static (MultidimensionalCoverageRegistration Registration, ZarrRegistration Derived) CreateDerivedPair()
        => (
            new MultidimensionalCoverageRegistration
            {
                Id = 12,
                LayerId = 42,
                Name = "climate",
                Format = MultidimensionalCoverageFormat.NetCdf4,
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "bucket",
                ObjectKey = "climate.nc",
                Variables = ["temperature"],
                CreatedAt = DateTimeOffset.UtcNow,
            },
            new ZarrRegistration
            {
                Id = 99,
                LayerId = 42,
                Name = "climate (Zarr)",
                Description = "Derived from multidimensional coverage 12.",
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "bucket",
                RootPath = "derived/climate.zarr",
                CreatedAt = DateTimeOffset.UtcNow,
            });
}
