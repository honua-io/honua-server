// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Server.Features.Protocols.Coverages.Multidimensional;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Coverages.Multidimensional;

public sealed class MultidimCoverageScanJobTests
{
    private const string GdalMdimInfoJson =
        """{"type":"group","driver":"netCDF","name":"/","arrays":{"sst":{"datatype":"Float32","dimensions":["/time"],"dimension_size":[3],"block_size":[1],"unit":"degC"}}}""";

    private const string GdalInfoJson =
        """{"geoTransform":[-156.55,0.1,0.0,20.85,0.0,-0.1],"cornerCoordinates":{"upperLeft":[-156.55,20.85],"lowerRight":[-156.05,20.45]},"metadata":{"":{"NETCDF_DIM_EXTRA":"{time}","time#units":"hours since 2026-01-01 00:00:00","NETCDF_DIM_time_VALUES":"{0,6,12}"}}}""";

    private static MultidimensionalCoverageRegistration Registration(long id = 7) => new()
    {
        Id = id,
        LayerId = 1,
        Name = "sst",
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "honua-cubes",
        ObjectKey = "maui/sst.nc",
        Variables = Array.Empty<string>(),
        CreatedAt = DateTimeOffset.UtcNow,
    };

    [UnitTest]
    public void BuildSpec_ProjectsProcessIdStepInputsAndNativeProfile()
    {
        var spec = MultidimCoverageScanJob.BuildSpec(Registration(id: 42));

        spec.Kind.Should().Be(ExecutionJobKind.Geoprocessing);
        spec.RuntimeProfile.Should().Be(RuntimeProfiles.Native);

        spec.Parameters[ExecutionJobParameterKeys.GeoprocessingProcessDefinitions]
            .Should().Be(MultidimCoverageScanJob.ProcessId);
        spec.Parameters["honua.geoprocessing.step.0.provider"].Should().Be("AwsS3");
        spec.Parameters["honua.geoprocessing.step.0.bucket"].Should().Be("honua-cubes");
        spec.Parameters["honua.geoprocessing.step.0.objectKey"].Should().Be("maui/sst.nc");
        spec.Parameters[MultidimCoverageScanJob.RegistrationIdParam].Should().Be("42");
    }

    [UnitTest]
    public void IsScanJob_TrueForScanSpec_FalseOtherwise()
    {
        var scan = JobWith(MultidimCoverageScanJob.BuildSpec(Registration()));
        MultidimCoverageScanJob.IsScanJob(scan).Should().BeTrue();

        var other = JobWith(new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "local",
            WorkloadName = "other",
            Parameters = new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "gdal.ogr2ogr",
            },
        });
        MultidimCoverageScanJob.IsScanJob(other).Should().BeFalse();
    }

    [UnitTest]
    public void TryGetRegistrationId_RoundTrips()
    {
        var job = JobWith(MultidimCoverageScanJob.BuildSpec(Registration(id: 99)));

        MultidimCoverageScanJob.TryGetRegistrationId(job, out var id).Should().BeTrue();
        id.Should().Be(99);
    }

    [UnitTest]
    public void TryMapArtifact_DecodesEnvelopeMapsAndEnriches()
    {
        var envelope =
            $$"""{"mdiminfo":{{GdalMdimInfoJson}},"info":{{GdalInfoJson}}}""";
        var artifact = "data:application/json;base64," +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope));

        var metadata = MultidimCoverageScanJob.TryMapArtifact(
            artifact, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>());

        metadata.Should().NotBeNull();
        metadata!.Variables.Should().ContainSingle().Which.Name.Should().Be("sst");
        // Enrichment from the gdalinfo block fills extent + resolution.
        metadata.Extent.Should().NotBeNull();
        metadata.Resolution.X.Should().BeApproximately(0.1, 1e-9);
    }

    [UnitTest]
    public void TryMapArtifact_MdimOnlyEnvelope_StillMaps()
    {
        var envelope = $$"""{"mdiminfo":{{GdalMdimInfoJson}}}""";
        var artifact = "data:application/json;base64," +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope));

        var metadata = MultidimCoverageScanJob.TryMapArtifact(
            artifact, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>());

        metadata.Should().NotBeNull();
        metadata!.Variables.Should().ContainSingle().Which.Name.Should().Be("sst");
    }

    [UnitTest]
    public void TryMapArtifact_StorageCoordinatesOverrideClassicRasterOrientation()
    {
        foreach (var ascending in new[] { true, false })
        {
            var order = ascending ? "true" : "false";
            var envelope = $$"""{"mdiminfo":{{GdalMdimInfoJson}},"info":{{GdalInfoJson}},"yAxisAscending":{{order}}}""";
            var artifact = "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope));

            var metadata = MultidimCoverageScanJob.TryMapArtifact(
                artifact, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>());

            metadata.Should().NotBeNull();
            metadata!.YAxisAscending.Should().Be(ascending);
            metadata.Extent.Should().NotBeNull();
            metadata.Extent!.Value.YMin.Should().Be(20.45);
            metadata.Extent!.Value.YMax.Should().Be(20.85);
            metadata.Resolution.Should().Be((0.1, 0.1));
        }
    }

    [UnitTest]
    public void TryGetZarrRootPath_ReadsDerivedZarrFromEnvelope()
    {
        var envelope = """{"mdiminfo":""" + GdalMdimInfoJson + ""","zarr":{"rootPath":"maui/sst.zarr"}}""";
        var artifact = "data:application/json;base64," +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope));

        MultidimCoverageScanJob.TryGetZarrRootPath(artifact, out var rootPath).Should().BeTrue();
        rootPath.Should().Be("maui/sst.zarr");
    }

    [UnitTest]
    public void TryGetZarrRootPath_AbsentZarrBlock_ReturnsFalse()
    {
        var envelope = $$"""{"mdiminfo":{{GdalMdimInfoJson}}}""";
        var artifact = "data:application/json;base64," +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope));

        MultidimCoverageScanJob.TryGetZarrRootPath(artifact, out _).Should().BeFalse();
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_PreservesKnownOrientationWithoutClassicExtent()
    {
        foreach (var ascending in new[] { true, false })
        {
            var order = ascending ? "true" : "false";
            // Remote HDF5 can report CF coordinates while gdalinfo fails.
            var envelope = $$"""{"mdiminfo":{{GdalMdimInfoJson}},"yAxisAscending":{{order}}}""";
            var artifact = "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope));
            var source = MultidimCoverageScanJob.TryMapArtifact(
                artifact, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>());
            source.Should().NotBeNull();
            source!.Extent.Should().BeNull();
            source.HasYAxisOrientation.Should().BeTrue();
            var zarr = new ZarrStoreMetadata(
                ZarrFormatVersion.V2, 4326,
                new RasterExtent { XMin = -122.525, YMin = 37.675, XMax = -122.325, YMax = 37.875, Srid = 4326 },
                [], null, null, null, null, YAxisAscending: !ascending);

            var enriched = MultidimCoverageScanJob.EnrichDerivedZarrMetadata(zarr, source);

            enriched.YAxisAscending.Should().Be(ascending);
            enriched.Extent.Should().Be(zarr.Extent);
        }
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_CarriesSourceGridAndAxes()
    {
        var array = new ZarrArrayMetadata(
            "sst", ZarrFormatVersion.V2, "sst", [3, 4, 4, 5], [1, 4, 4, 5], "<f4", "C", null, double.NaN,
            ["time", "elevation", "latitude", "longitude"]);
        var zarr = new ZarrStoreMetadata(
            ZarrFormatVersion.V2, 0,
            new RasterExtent { XMin = 0, YMin = 0, XMax = 5, YMax = 4, Srid = 0 },
            [array], "sst", null, null, null);
        var source = new MultidimensionalCoverageMetadata
        {
            Format = MultidimensionalCoverageFormat.NetCdf4,
            Srid = 4326,
            Extent = new RasterExtent { XMin = -122.5, YMin = 37.7, XMax = -122.35, YMax = 37.85, Srid = 4326 },
            Resolution = (0.03, 0.0375),
            Temporal = new TemporalExtent(
                new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero), 3),
            Vertical = VerticalExtent.FromStoredLevels([1000, 700, 400, 100], "hPa"),
            YAxisAscending = true,
            Variables =
            [
                new MultidimensionalCoverageVariable(
                    "sst", "Float32",
                    [new MultidimensionalCoverageDimension("time", 3),
                     new MultidimensionalCoverageDimension("elevation", 4),
                     new MultidimensionalCoverageDimension("latitude", 4),
                     new MultidimensionalCoverageDimension("longitude", 5)],
                    null, null, null, null, null),
            ],
        };

        var enriched = MultidimCoverageScanJob.EnrichDerivedZarrMetadata(zarr, source);

        enriched.Srid.Should().Be(4326);
        enriched.Extent.Should().Be(source.Extent);
        enriched.SpatialXDimension.Should().Be("longitude");
        enriched.SpatialYDimension.Should().Be("latitude");
        enriched.TemporalDimension.Should().Be("time");
        enriched.Temporal.Should().Be(source.Temporal);
        enriched.Axes.Should().ContainSingle().Which.Name.Should().Be("elevation");
        enriched.YAxisAscending.Should().BeTrue();
    }

    private const string NetCdfLevels =
        """{"metadata":{"":{"NETCDF_DIM_EXTRA":"{level}","level#units":"hPa","NETCDF_DIM_level_VALUES":"{1000,850,500}"}}}""";

    private const string BandLevels =
        """{"bands":[{"metadata":{"":{"DIM_level_VALUE":"1000","DIM_level_UNIT":"hPa"}}},{"metadata":{"":{"DIM_level_VALUE":"850"}}},{"metadata":{"":{"DIM_level_VALUE":"500"}}}]}""";

    private const string RepeatedLevels =
        """{"bands":[{"metadata":{"":{"DIM_level_VALUE":"1000"}}},{"metadata":{"":{"DIM_level_VALUE":"1000"}}},{"metadata":{"":{"DIM_level_VALUE":"500"}}}]}""";

    [Theory]
    [InlineData(NetCdfLevels)]
    [InlineData(BandLevels)]
    [Trait("Tier", "Fast")]
    public void EnrichDerivedZarrMetadata_IrregularDescendingLevels_ResolveToTheirStoredIndex(string gdalInfo)
    {
        var store = DeriveLevelStore(gdalInfo);

        foreach (var (level, storedIndex) in new[] { (1000d, 0), (850d, 1), (500d, 2) })
        {
            ZarrDimensionSliceResolver.TryResolveSliceIndex(store, "level", level, out var index, out var error)
                .Should().BeTrue(error);
            index.Should().Be(storedIndex, "{0} hPa is stored there", level);
        }

        ZarrDimensionSliceResolver.TryResolveSliceIndex(store, "level", 675, out _, out _)
            .Should().BeFalse("no stored level is near 675 hPa");
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_LevelsDoNotCoverTheStoredAxis_RejectsLevelSelection()
    {
        var store = DeriveLevelStore(RepeatedLevels);

        ZarrDimensionSliceResolver.TryResolveSliceIndex(store, "level", 500, out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    private static ZarrStoreMetadata DeriveLevelStore(string gdalInfo)
    {
        var envelope = $$"""{"mdiminfo":{{GdalMdimInfoJson}},"info":{{gdalInfo}}}""";
        var source = MultidimCoverageScanJob.TryMapArtifact(
            "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope)),
            MultidimensionalCoverageFormat.NetCdf4,
            []);
        var array = new ZarrArrayMetadata(
            "sst", ZarrFormatVersion.V2, "sst", [3, 4, 5], [1, 4, 5], "<f4", "C", null, double.NaN,
            ["level", "latitude", "longitude"]);
        var derived = new ZarrStoreMetadata(
            ZarrFormatVersion.V2, 4326,
            new RasterExtent { XMin = 0, YMin = 0, XMax = 5, YMax = 4, Srid = 4326 },
            [array], "sst", null, null, null);
        return MultidimCoverageScanJob.EnrichDerivedZarrMetadata(derived, source!);
    }

    [UnitTest]
    public void TryMapArtifact_RejectsNonDataUriOrWrongType()
    {
        MultidimCoverageScanJob.TryMapArtifact(
            null, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Should().BeNull();
        MultidimCoverageScanJob.TryMapArtifact(
            "not-a-data-uri", MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Should().BeNull();
        MultidimCoverageScanJob.TryMapArtifact(
            "data:text/plain;base64,QQ==", MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Should().BeNull();
    }

    private static ExecutionJobRecord JobWith(ExecutionJobSpec spec)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = "covscan-test",
            Status = ExecutionJobStatus.Succeeded,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = spec,
        };
    }
}
