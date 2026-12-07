// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ShapefileArchiveDatasetsTests
{
    [UnitTest]
    [Operation(Operations.Import)]
    public void Select_OneShapefile_ReturnsIt()
    {
        using var archive = CreateArchive("parcels.shp", "parcels.dbf", "parcels.prj", "readme.txt");

        var dataset = ShapefileArchiveDatasets.Select(archive, sourceLayer: null);

        dataset.BaseName.Should().Be("parcels");
        dataset.PrjEntry.Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Select_SeveralShapefilesWithoutSourceLayer_RejectsListingEach()
    {
        using var archive = CreateArchive(
            "parcels.shp", "parcels.dbf", "roads.shp", "roads.dbf", "zoning/zoning.shp", "zoning/zoning.dbf");

        var act = () => ShapefileArchiveDatasets.Select(archive, sourceLayer: null);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("This zip has 3 shapefiles (parcels, roads, zoning/zoning); choose one with sourceLayer.");
    }

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("roads", "roads")]
    [InlineData("ZONING", "zoning")]
    [InlineData("zoning/zoning", "zoning")]
    public void Select_SeveralShapefilesWithSourceLayer_ReturnsTheNamedOne(string sourceLayer, string expectedBaseName)
    {
        using var archive = CreateArchive(
            "parcels.shp", "parcels.dbf", "roads.shp", "roads.dbf", "zoning/zoning.shp", "zoning/zoning.dbf");

        var dataset = ShapefileArchiveDatasets.Select(archive, sourceLayer);

        dataset.BaseName.Should().Be(expectedBaseName);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Select_SourceLayerNotInZip_RejectsListingEach()
    {
        using var archive = CreateArchive("parcels.shp", "parcels.dbf", "roads.shp", "roads.dbf");

        var act = () => ShapefileArchiveDatasets.Select(archive, "rivers");

        act.Should().Throw<InvalidDataException>()
            .WithMessage("This zip has no shapefile named 'rivers'. Its shapefiles are: parcels, roads. Choose one with sourceLayer.");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Select_NoCompleteShapefile_RejectsAsBefore()
    {
        using var archive = CreateArchive("parcels.shp", "roads.dbf");

        var act = () => ShapefileArchiveDatasets.Select(archive, sourceLayer: null);

        act.Should().Throw<InvalidDataException>().WithMessage("Zip does not contain required .shp and .dbf files.");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Select_ComponentsDifferingOnlyInCase_RejectsInsteadOfPairingThem()
    {
        using var archive = CreateArchive("roads.shp", "roads.dbf", "ROADS.shp", "ROADS.dbf");

        var act = () => ShapefileArchiveDatasets.Select(archive, sourceLayer: null);

        act.Should().Throw<InvalidDataException>().WithMessage("*more than one 'roads.shp'*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Select_MacOsFinderZip_IgnoresResourceForksAndFolderSettings()
    {
        using var archive = CreateArchive(
            "data.shp", "data.dbf", "data.prj", ".DS_Store",
            "__MACOSX/._data.shp", "__MACOSX/._data.dbf", "__MACOSX/._data.prj",
            "parcels/._parcels.shp", "parcels/._parcels.dbf");

        var dataset = ShapefileArchiveDatasets.Select(archive, sourceLayer: null);

        dataset.DisplayName.Should().Be("data");
        dataset.ShpEntry.FullName.Should().Be("data.shp");
    }

    private static ZipArchive CreateArchive(params string[] entryNames)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entryName in entryNames)
            {
                using var entry = archive.CreateEntry(entryName).Open();
                entry.WriteByte(0);
            }
        }

        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }
}
