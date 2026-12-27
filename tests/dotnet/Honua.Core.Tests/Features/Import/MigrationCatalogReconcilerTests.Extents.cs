// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class MigrationCatalogReconcilerTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(new double[] { 6_100_000, 2_000_000, 6_000_000, 1_900_000 })]
    [InlineData(new double[] { 6_100_000, 2_000_000, 6_200_000, 2_100_000 })]
    public void Reconcile_ReversedOrTouchingExtent_DoesNotReportMismatch(double[] sourceBbox)
    {
        var outcome = MigrationCatalogReconciler.ReconcileResource(
            BuildInventoryResource(), BuildPublishedResource(), sourceBbox: sourceBbox);

        outcome.Findings.Should().NotContain(finding =>
            finding.Code == MigrationCatalogReconciliationCodes.ExtentMismatch);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData(new double[0])]
    [InlineData(new double[] { 1, 2, 3 })]
    public void Reconcile_MissingOrMalformedSourceExtent_OmitsExtentComparison(double[]? sourceBbox)
    {
        var outcome = MigrationCatalogReconciler.ReconcileResource(
            BuildInventoryResource(), BuildPublishedResource(), sourceBbox: sourceBbox);

        outcome.Findings.Should().NotContain(finding =>
            finding.Code == MigrationCatalogReconciliationCodes.ExtentMismatch ||
            finding.Code == MigrationCatalogReconciliationCodes.ExtentMissing);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(102100, 3857)]
    [InlineData(900913, 3857)]
    [InlineData(3857, 102100)]
    public void Reconcile_GsrWebMercatorAliasAgainstEpsg3857_DoesNotReportSridMismatch(int inventorySrid, int publishedSrid)
    {
        var inventory = BuildInventoryResource() with
        {
            SpatialReferences =
            [
                new MigrationSpatialReferenceInfo { Role = "declared", SourceValue = "WGS_1984_Web_Mercator_Auxiliary_Sphere", Srid = inventorySrid }
            ]
        };
        var published = BuildPublishedResource() with
        {
            Spatial = BuildPublishedResource().Spatial! with
            {
                SpatialReference = new MetadataV2SpatialReference { Srid = publishedSrid, Crs = $"EPSG:{publishedSrid}" }
            }
        };

        var outcome = MigrationCatalogReconciler.ReconcileResource(inventory, published);

        outcome.Findings.Should().NotContain(finding => finding.Code == MigrationCatalogReconciliationCodes.SridMismatch);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Reconcile_PlannedGsrWebMercatorTargetPublishedAs3857_DoesNotReportSridMismatch()
    {
        var published = BuildPublishedResource() with
        {
            Spatial = BuildPublishedResource().Spatial! with
            {
                SpatialReference = new MetadataV2SpatialReference { Srid = 3857, Crs = "EPSG:3857" }
            }
        };

        var report = MigrationCatalogReconciler.BuildReport("run-web-mercator", "geoservices-rest",
        [
            new MigrationCatalogReconciliationInput
            {
                Resource = BuildInventoryResource(),
                PublishedResource = published,
                PlannedTargetSrid = 102100
            }
        ]);

        report.Resources.Single().Findings.Should().NotContain(finding => finding.Code == MigrationCatalogReconciliationCodes.SridMismatch);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Reconcile_GeographicAntimeridianSourceVsCentralHemisphere_ReportsExtentMismatch()
    {
        var inventory = BuildInventoryResource() with
        {
            SpatialReferences =
            [
                new MigrationSpatialReferenceInfo { Role = "declared", SourceValue = "EPSG:4326", Srid = 4326 }
            ]
        };
        var published = BuildPublishedResource() with
        {
            Spatial = BuildPublishedResource().Spatial! with
            {
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326" },
                Bbox = new MetadataV2Bbox { West = 0, South = -10, East = 10, North = 10 }
            }
        };

        var outcome = MigrationCatalogReconciler.ReconcileResource(
            inventory,
            published,
            sourceBbox: [170, -10, -170, 10]);

        outcome.Findings.Should().ContainSingle(finding => finding.Code == MigrationCatalogReconciliationCodes.ExtentMismatch)
            .Which.Expected.Should().Be("[170,-10,-170,10]");
    }
}
