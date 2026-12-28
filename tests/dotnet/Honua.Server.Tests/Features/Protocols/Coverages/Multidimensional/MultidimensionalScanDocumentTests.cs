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
        var metadata = CreateCompleteMetadata();

        var doc = MultidimensionalScanDocumentBuilder.BuildDocument(metadata);

        doc.Should().NotBeNull();
        doc!.Schema.Should().Be(MultidimensionalScanDocument.SchemaId);
        doc.Srid.Should().Be(4326);
        doc.YAxisAscending.Should().BeTrue();
        doc.Omissions.Should().BeEmpty();
        doc.Groups.Should().ContainSingle().Which.Path.Should().Be("/");
        doc.Conventions!.CfVersion.Should().Be("1.8");
        doc.Conventions.Crs!.Authority.Should().Be("EPSG");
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
            "conventions_missing",
            "chunk_layout_unavailable");
        doc.Omissions.Should().AllSatisfy(o => o.Category.Should().NotBeNullOrWhiteSpace());
    }

    [UnitTest]
    public void BuildPublicDocument_ExcludesStorageLocationsAndIncludesDerivedLinks()
    {
        var (registration, derived) = CreateDerivedPair();
        var links = MultidimensionalScanDocumentBuilder.BuildDerivedLinks(registration, derived, serviceId: "climate-svc");

        var doc = MultidimensionalScanDocumentBuilder.BuildPublicDocument(registration, links);

        doc.Should().NotBeNull();
        doc!.CoverageId.Should().Be(12);
        doc.LayerId.Should().Be(42);
        doc.DerivedLinks!.ZarrStoreId.Should().Be(99);
        doc.DerivedLinks.ZarrVersion.Should().Be("v1:abcdef0123456789abcdef0123456789");

        var json = JsonSerializer.Serialize(doc, MultidimensionalCoverageJsonContext.Default.MultidimensionalScanDocument);
        json.Should().NotContain("secret-bucket");
        json.Should().NotContain("private/climate.nc");
        json.Should().NotContain("derived/climate.zarr");
        json.Should().NotContain("AwsS3");
    }

    [UnitTest]
    public void MatchRecordedDerivedZarr_UsesRecordedIdNotDescription()
    {
        var (registration, derived) = CreateDerivedPair();
        var renamed = derived with { Description = "Manually edited description" };
        var impostor = derived with { Id = 100, Description = "Derived from multidimensional coverage 12." };

        MultidimensionalScanDocumentBuilder.MatchRecordedDerivedZarr(registration, renamed).Should().BeSameAs(renamed);
        MultidimensionalScanDocumentBuilder.MatchRecordedDerivedZarr(registration, impostor).Should().BeNull();
    }

    [UnitTest]
    public void BuildDerivedLinks_UnresolvedService_OmitsServiceLinksAndExposesVersion()
    {
        var (registration, derived) = CreateDerivedPair();

        var links = MultidimensionalScanDocumentBuilder.BuildDerivedLinks(registration, derived, serviceId: null);
        links!.ZarrStoreId.Should().Be(99);
        links.ZarrVersion.Should().Be("v1:abcdef0123456789abcdef0123456789");
        links.ZarrTilesTemplate.Should().Contain("storeId=99");
        links.ZarrPlanUrl.Should().Be("/api/v1/datacubes/42/plan?storeId=99");
        links.OgcCoveragesUrl.Should().Be("/ogc/coverages/collections/42/coverage");
        links.OgcCoveragesCollectionUrl.Should().Be("/ogc/coverages/collections/42");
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

    private static MultidimensionalCoverageMetadata CreateCompleteMetadata() => new()
    {
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Srid = 4326,
        Extent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
        Resolution = (0.25, 0.25),
        Temporal = new TemporalExtent(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1), 24),
        Vertical = new VerticalExtent(0, 1000, 5, "m"),
        YAxisAscending = true,
        HasYAxisOrientation = true,
        Conventions = new MultidimensionalCoverageConventions
        {
            RawConventions = "CF-1.8",
            CfVersion = "1.8",
            Crs = new MultidimensionalCrsConvention { Srid = 4326, Authority = "EPSG", Code = "4326", Name = "WGS 84", Source = "cf_geographic_units" },
            Temporal = new MultidimensionalTemporalConvention { CoordinateName = "time", Units = "hours since 1970-01-01 00:00:00", Calendar = "gregorian", StandardName = "time" },
            Vertical = new MultidimensionalVerticalConvention { CoordinateName = "z", Units = "m", Positive = "up", StandardName = "height" },
        },
        Groups =
        [
            new MultidimensionalCoverageGroup { Path = "/", Name = "/", Variables = ["temperature"] },
        ],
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

    private static (MultidimensionalCoverageRegistration Registration, ZarrRegistration Derived) CreateDerivedPair()
        => (
            new MultidimensionalCoverageRegistration
            {
                Id = 12,
                LayerId = 42,
                Name = "climate",
                Format = MultidimensionalCoverageFormat.NetCdf4,
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "secret-bucket",
                ObjectKey = "private/climate.nc",
                Variables = ["temperature"],
                Metadata = CreateCompleteMetadata() with
                {
                    DerivedZarr = new MultidimensionalDerivedZarrReference
                    {
                        ZarrStoreId = 99,
                        Version = "v1:abcdef0123456789abcdef0123456789",
                    },
                },
                MetadataScannedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            new ZarrRegistration
            {
                Id = 99,
                LayerId = 42,
                Name = "climate (Zarr)",
                Description = "Custom description",
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "secret-bucket",
                RootPath = "derived/climate.zarr",
                CreatedAt = DateTimeOffset.UtcNow,
            });
}
