// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Server.Features.Protocols.Coverages.Multidimensional;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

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

        var mapped = MultidimCoverageScanJob.MapArtifact(
            artifact, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>());
        var metadata = mapped.Metadata;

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

        var metadata = MultidimCoverageScanJob.MapArtifact(
            artifact, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Metadata;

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

            var metadata = MultidimCoverageScanJob.MapArtifact(
                artifact, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Metadata;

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
            var source = MultidimCoverageScanJob.MapArtifact(
                artifact, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Metadata;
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
        enriched.EnrichedFromSource.Should().BeTrue();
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
        var store = DeriveAxisStore(gdalInfo, "level");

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
        var store = DeriveAxisStore(RepeatedLevels, "level");

        ZarrDimensionSliceResolver.TryResolveSliceIndex(store, "level", 500, out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    private const string IrregularNetCdfTimes =
        """{"metadata":{"":{"NETCDF_DIM_EXTRA":"{time}","time#units":"days since 2000-01-01 00:00:00","NETCDF_DIM_time_VALUES":"{0,7305,7671}"}}}""";

    private const string IrregularBandTimes =
        """{"bands":[{"metadata":{"":{"DIM_time_VALUE":"2000-01-01T00:00:00Z"}}},{"metadata":{"":{"DIM_time_VALUE":"2020-01-01T00:00:00Z"}}},{"metadata":{"":{"DIM_time_VALUE":"2021-01-01T00:00:00Z"}}}]}""";

    private const string DescendingBandTimes =
        """{"bands":[{"metadata":{"":{"DIM_time_VALUE":"2021-01-01T00:00:00Z"}}},{"metadata":{"":{"DIM_time_VALUE":"2020-01-01T00:00:00Z"}}},{"metadata":{"":{"DIM_time_VALUE":"2019-01-01T00:00:00Z"}}}]}""";

    private const string RegularAscendingNetCdfTimes =
        """{"metadata":{"":{"NETCDF_DIM_EXTRA":"{time}","time#units":"days since 2000-01-01 00:00:00","NETCDF_DIM_time_VALUES":"{0,1,2}"}}}""";

    private const string RepeatedBandTimes =
        """{"bands":[{"metadata":{"":{"DIM_time_VALUE":"2000-01-01T00:00:00Z"}}},{"metadata":{"":{"DIM_time_VALUE":"2000-01-01T00:00:00Z"}}},{"metadata":{"":{"DIM_time_VALUE":"2000-01-02T00:00:00Z"}}}]}""";

    [Theory]
    [InlineData(IrregularNetCdfTimes)]
    [InlineData(IrregularBandTimes)]
    [Trait("Tier", "Fast")]
    public void EnrichDerivedZarrMetadata_IrregularTimeInstants_RefusesTimeSelection(string gdalInfo)
    {
        var store = DeriveAxisStore(gdalInfo, "time");

        store.Temporal.Should().BeNull();
        foreach (var instant in new[]
                 {
                     new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
                     new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
                     new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero),
                 })
        {
            ZarrDimensionSliceResolver.TryResolveSliceIndex(
                    store, "time", instant.ToUnixTimeMilliseconds(), out _, out var error)
                .Should().BeFalse("an irregular time axis must be refused rather than resolving to another step");
            error.Should().NotBeNullOrEmpty();
        }
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_DescendingTimeInstants_RefusesTimeSelection()
    {
        var store = DeriveAxisStore(DescendingBandTimes, "time");

        store.Temporal.Should().BeNull();
        ZarrDimensionSliceResolver.TryResolveSliceIndex(
                store, "time", new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), out _, out var error)
            .Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_RegularAscendingTimeInstants_ResolvesToTheirStoredIndex()
    {
        var store = DeriveAxisStore(RegularAscendingNetCdfTimes, "time");

        store.Temporal.Should().NotBeNull();
        foreach (var (instant, storedIndex) in new[]
                 {
                     (new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), 0),
                     (new DateTimeOffset(2000, 1, 2, 0, 0, 0, TimeSpan.Zero), 1),
                     (new DateTimeOffset(2000, 1, 3, 0, 0, 0, TimeSpan.Zero), 2),
                 })
        {
            ZarrDimensionSliceResolver.TryResolveSliceIndex(
                    store, "time", instant.ToUnixTimeMilliseconds(), out var index, out var error)
                .Should().BeTrue(error);
            index.Should().Be(storedIndex);
        }
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_TimeInstantsDoNotCoverTheStoredAxis_RejectsTimeSelection()
    {
        var store = DeriveAxisStore(RepeatedBandTimes, "time");

        store.Temporal.Should().BeNull();
        ZarrDimensionSliceResolver.TryResolveSliceIndex(
                store, "time", new DateTimeOffset(2000, 1, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), out _, out var error)
            .Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_EnsembleAndLevelWithEqualLengths_AttachesVerticalAxisOnlyToLevel()
    {
        const string gdalInfo =
            """
            {
              "metadata": {
                "": {
                  "NETCDF_DIM_EXTRA": "{ensemble,level}",
                  "NETCDF_DIM_ensemble_VALUES": "{1,2,3}",
                  "level#units": "hPa",
                  "NETCDF_DIM_level_VALUES": "{1000,850,500}"
                }
              }
            }
            """;
        var envelope = $$"""{"mdiminfo":{{GdalMdimInfoJson}},"info":{{gdalInfo}}}""";
        var source = MultidimCoverageScanJob.MapArtifact(
            "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope)),
            MultidimensionalCoverageFormat.NetCdf4,
            []).Metadata!;
        var array = new ZarrArrayMetadata(
            "sst", ZarrFormatVersion.V2, "sst", [3, 3, 4, 5], [1, 1, 4, 5], "<f4", "C", null, double.NaN,
            ["ensemble", "level", "latitude", "longitude"]);
        var derived = new ZarrStoreMetadata(
            ZarrFormatVersion.V2, 4326,
            new RasterExtent { XMin = 0, YMin = 0, XMax = 5, YMax = 4, Srid = 4326 },
            [array], "sst", null, null, null);

        var enriched = MultidimCoverageScanJob.EnrichDerivedZarrMetadata(derived, source);

        enriched.Axes.Should().ContainSingle();
        var levelAxis = enriched.Axes[0];
        levelAxis.Name.Should().Be("level");
        levelAxis.Unit.Should().Be("hPa");
        levelAxis.Coordinates.Should().Equal(1000, 850, 500);
        ZarrDimensionSliceResolver.TryResolveSliceIndex(enriched, "level", 850, out var index, out var error)
            .Should().BeTrue(error);
        index.Should().Be(1);
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_EnsembleOnly_DoesNotAttachVerticalAxis()
    {
        const string gdalInfo =
            """
            {
              "metadata": {
                "": {
                  "NETCDF_DIM_EXTRA": "{ensemble}",
                  "ensemble#units": "1",
                  "NETCDF_DIM_ensemble_VALUES": "{1,2,3}"
                }
              }
            }
            """;
        var envelope = $$"""{"mdiminfo":{{GdalMdimInfoJson}},"info":{{gdalInfo}}}""";
        var source = MultidimCoverageScanJob.MapArtifact(
            "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope)),
            MultidimensionalCoverageFormat.NetCdf4,
            []).Metadata!;
        var array = new ZarrArrayMetadata(
            "sst", ZarrFormatVersion.V2, "sst", [3, 4, 5], [1, 4, 5], "<f4", "C", null, double.NaN,
            ["ensemble", "latitude", "longitude"]);
        var derived = new ZarrStoreMetadata(
            ZarrFormatVersion.V2, 4326,
            new RasterExtent { XMin = 0, YMin = 0, XMax = 5, YMax = 4, Srid = 4326 },
            [array], "sst", null, null, null);

        var enriched = MultidimCoverageScanJob.EnrichDerivedZarrMetadata(derived, source);

        enriched.Axes.Should().BeEmpty();
    }

    [UnitTest]
    public void EnrichDerivedZarrMetadata_RoundedSourceInstants_KeepsTheTimeAxisReadFromTheStore()
    {
        const string roundedHourlyTimes =
            """{"bands":[{"metadata":{"":{"DIM_time_VALUE":"2000-01-01T00:00:00Z"}}},{"metadata":{"":{"DIM_time_VALUE":"2000-01-01T01:00:00.050Z"}}},{"metadata":{"":{"DIM_time_VALUE":"2000-01-01T02:00:00Z"}}}]}""";
        var start = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var readFromStore = new TemporalExtent(start, start.AddHours(2), 3);

        var store = DeriveAxisStore(roundedHourlyTimes, "time", readFromStore);

        store.Temporal.Should().Be(readFromStore);
    }

    private static ZarrStoreMetadata DeriveAxisStore(
        string gdalInfo,
        string extraDimension,
        TemporalExtent? readFromStore = null)
    {
        var envelope = $$"""{"mdiminfo":{{GdalMdimInfoJson}},"info":{{gdalInfo}}}""";
        var source = MultidimCoverageScanJob.MapArtifact(
            "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope)),
            MultidimensionalCoverageFormat.NetCdf4,
            []).Metadata;
        var array = new ZarrArrayMetadata(
            "sst", ZarrFormatVersion.V2, "sst", [3, 4, 5], [1, 4, 5], "<f4", "C", null, double.NaN,
            [extraDimension, "latitude", "longitude"]);
        var derived = new ZarrStoreMetadata(
            ZarrFormatVersion.V2, 4326,
            new RasterExtent { XMin = 0, YMin = 0, XMax = 5, YMax = 4, Srid = 4326 },
            [array], "sst", null, null, null);
        return MultidimCoverageScanJob.EnrichDerivedZarrMetadata(derived with { Temporal = readFromStore }, source!);
    }

    [UnitTest]
    public void TryMapArtifact_RejectsNonDataUriOrWrongType()
    {
        MultidimCoverageScanJob.MapArtifact(
            null, MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Metadata.Should().BeNull();
        MultidimCoverageScanJob.MapArtifact(
            "not-a-data-uri", MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Metadata.Should().BeNull();
        MultidimCoverageScanJob.MapArtifact(
            "data:text/plain;base64,QQ==", MultidimensionalCoverageFormat.NetCdf4, Array.Empty<string>()).Metadata.Should().BeNull();
    }

    [UnitTest]
    public void MapArtifact_UnsupportedConvention_ReturnsStableProblemCode()
    {
        const string envelope = """{"mdiminfo":{"type":"group","name":"/","attributes":{"Conventions":"UGRID-1.0"},"arrays":{"m":{"datatype":"Float32","dimensions":["/n"],"dimension_size":[2]}}}}""";
        var artifact = "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope));

        var mapped = MultidimCoverageScanJob.MapArtifact(artifact, MultidimensionalCoverageFormat.NetCdf4, []);

        mapped.Metadata.Should().BeNull();
        mapped.Problem!.Code.Should().Be(MultidimensionalCoverageProblemCodes.UnsupportedConvention);
    }

    [UnitTest]
    public async Task RegisterDerivedZarrAsync_ExistingRegistration_RefreshesMetadataWithoutDuplicateRegisterAndKeepsVersionStable()
    {
        var registration = RegistrationWithMetadata();
        var store = new StubZarrStore([ExistingDerivedZarr(registration)]);
        var reader = BuildConsolidatedZarrReader(registration.Provider);
        var context = new DerivedZarrRegistrationContext
        {
            ZarrStore = store,
            ZarrMetadataReader = new ZarrMetadataExtractor(),
            RangeReaders = [reader],
            Registration = registration,
            ZarrRootPath = "maui/sst.zarr",
            SourceMetadata = registration.Metadata,
            Logger = NullLogger.Instance,
        };

        var first = await MultidimCoverageScanJob.RegisterDerivedZarrAsync(context, CancellationToken.None);
        var second = await MultidimCoverageScanJob.RegisterDerivedZarrAsync(
            context with { ExistingDerivedZarr = first.Reference }, CancellationToken.None);

        store.RegisterCalls.Should().Be(0);
        store.Updated.Should().HaveCount(2);
        first.Problem.Should().BeNull();
        first.Reference!.ZarrStoreId.Should().Be(99);
        second.Reference!.ZarrStoreId.Should().Be(99);
        second.Reference.Version.Should().Be(first.Reference.Version);
        second.Reference.RecordedAt.Should().Be(first.Reference.RecordedAt);
    }

    [UnitTest]
    public async Task RegisterDerivedZarrAsync_UnsupportedCodec_ReturnsZarrSupportReasonCode()
    {
        var registration = RegistrationWithMetadata();
        var store = new StubZarrStore([ExistingDerivedZarr(registration)]);
        var reader = BuildUnsupportedCodecZarrReader(registration.Provider);

        var result = await MultidimCoverageScanJob.RegisterDerivedZarrAsync(
            new DerivedZarrRegistrationContext
            {
                ZarrStore = store,
                ZarrMetadataReader = new ZarrMetadataExtractor(),
                RangeReaders = [reader],
                Registration = registration,
                ZarrRootPath = "maui/sst.zarr",
                SourceMetadata = registration.Metadata,
                Logger = NullLogger.Instance,
            },
            CancellationToken.None);

        result.Reference.Should().BeNull();
        result.Problem.Should().NotBeNull();
        result.Problem!.Code.Should().Be(ZarrSupportMatrix.UnsupportedCodec);
        result.Problem.ZarrReasonCode.Should().Be(ZarrSupportMatrix.UnsupportedCodec);
    }

    [UnitTest]
    public async Task RegisterDerivedZarrAsync_SupersededMetadataWrite_BuildsReferenceFromWinningCatalogRow()
    {
        var registration = RegistrationWithMetadata();
        var winningMetadata = new ZarrStoreMetadata(
            ZarrFormatVersion.V3,
            4326,
            new RasterExtent { XMin = -156.5, YMin = 20.4, XMax = -156.0, YMax = 20.9, Srid = 4326 },
            [],
            PrimaryVariable: "winning_var",
            SpatialXDimension: "longitude",
            SpatialYDimension: "latitude",
            TemporalDimension: null);
        var store = new StubZarrStore([ExistingDerivedZarr(registration)])
        {
            UpdateSucceeds = false,
            AfterSuperseded = ExistingDerivedZarr(registration) with { RootVersion = "zarr.json#WINNING", Metadata = winningMetadata },
        };

        var result = await MultidimCoverageScanJob.RegisterDerivedZarrAsync(
            BuildDerivedRegistrationContext(registration, store, BuildConsolidatedZarrReader(registration.Provider)),
            CancellationToken.None);

        result.Problem.Should().BeNull();
        result.Reference.Should().NotBeNull();
        result.Reference!.RootVersion.Should().Be("zarr.json#WINNING");
        result.Reference.ZarrFormat.Should().Be("v3");
        result.Reference.PrimaryVariable.Should().Be("winning_var");
    }

    [UnitTest]
    public async Task RegisterDerivedZarrAsync_DeletedDuringRefresh_ReturnsDerivedZarrFailedProblem()
    {
        var registration = RegistrationWithMetadata();
        var store = new StubZarrStore([ExistingDerivedZarr(registration)])
        {
            UpdateSucceeds = false,
            DeletedOnSupersededRead = true,
        };

        var result = await MultidimCoverageScanJob.RegisterDerivedZarrAsync(
            BuildDerivedRegistrationContext(registration, store, BuildConsolidatedZarrReader(registration.Provider)),
            CancellationToken.None);

        result.Reference.Should().BeNull();
        result.Problem.Should().NotBeNull();
        result.Problem!.Code.Should().Be(MultidimensionalCoverageProblemCodes.DerivedZarrFailed);
    }

    private static DerivedZarrRegistrationContext BuildDerivedRegistrationContext(
        MultidimensionalCoverageRegistration registration,
        IZarrStore store,
        ICloudRangeReader reader) => new()
        {
            ZarrStore = store,
            ZarrMetadataReader = new ZarrMetadataExtractor(),
            RangeReaders = [reader],
            Registration = registration,
            ZarrRootPath = "maui/sst.zarr",
            SourceMetadata = registration.Metadata,
            Logger = NullLogger.Instance,
        };

    private static ICloudRangeReader BuildUnsupportedCodecZarrReader(CloudStorageProvider provider)
    {
        var bytes = Encoding.UTF8.GetBytes("""
            {"zarr_consolidated_format":1,"metadata":{
              ".zgroup":{"zarr_format":2},
              "sst/.zarray":{"zarr_format":2,"shape":[2,2],"chunks":[2,2],"dtype":"<f4","compressor":{"id":"blosc"},"fill_value":null,"order":"C","filters":null},
              "sst/.zattrs":{"_ARRAY_DIMENSIONS":["latitude","longitude"]}
            }}
            """);
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(provider);
        reader.GetObjectSizeAsync(Arg.Any<string>(), "maui/sst.zarr/.zmetadata", Arg.Any<CancellationToken>())
            .Returns((long)bytes.Length);
        reader.ReadRangeAsync(Arg.Any<string>(), "maui/sst.zarr/.zmetadata", Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => bytes.AsSpan((int)call.ArgAt<long>(2), Math.Min(call.ArgAt<int>(3), bytes.Length - (int)call.ArgAt<long>(2))).ToArray());
        return reader;
    }

    private static MultidimensionalCoverageRegistration RegistrationWithMetadata()
        => Registration(id: 7) with
        {
            Metadata = new MultidimensionalCoverageMetadata
            {
                Format = MultidimensionalCoverageFormat.NetCdf4,
                Srid = 4326,
                Extent = new RasterExtent { XMin = -156.5, YMin = 20.4, XMax = -156.0, YMax = 20.9, Srid = 4326 },
                Resolution = (0.1, 0.1),
                YAxisAscending = true,
                HasYAxisOrientation = true,
                Variables = [],
            },
        };

    private static ZarrRegistration ExistingDerivedZarr(MultidimensionalCoverageRegistration registration)
        => new()
        {
            Id = 99,
            LayerId = registration.LayerId,
            Name = "sst (Zarr)",
            Provider = registration.Provider,
            Bucket = registration.Bucket,
            RootPath = "maui/sst.zarr",
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static ICloudRangeReader BuildConsolidatedZarrReader(CloudStorageProvider provider)
    {
        var bytes = Encoding.UTF8.GetBytes("""
            {"zarr_consolidated_format":1,"metadata":{
              ".zgroup":{"zarr_format":2},
              "sst/.zarray":{"zarr_format":2,"shape":[2,2],"chunks":[2,2],"dtype":"<f4","compressor":null,"fill_value":null,"order":"C","filters":null},
              "sst/.zattrs":{"_ARRAY_DIMENSIONS":["latitude","longitude"]}
            }}
            """);
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(provider);
        reader.GetObjectSizeAsync(Arg.Any<string>(), "maui/sst.zarr/.zmetadata", Arg.Any<CancellationToken>())
            .Returns((long)bytes.Length);
        reader.ReadRangeAsync(Arg.Any<string>(), "maui/sst.zarr/.zmetadata", Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => bytes.AsSpan((int)call.ArgAt<long>(2), Math.Min(call.ArgAt<int>(3), bytes.Length - (int)call.ArgAt<long>(2))).ToArray());
        return reader;
    }

    private sealed class StubZarrStore(ZarrRegistration[] initial) : IZarrStore
    {
        private bool _superseded;

        public int RegisterCalls { get; private set; }
        public bool UpdateSucceeds { get; init; } = true;
        public ZarrRegistration? AfterSuperseded { get; init; }
        public bool DeletedOnSupersededRead { get; init; }
        public List<(long Id, ZarrStoreMetadata Metadata)> Updated { get; } = [];

        public Task<ZarrRegistration?> GetAsync(long id, CancellationToken cancellationToken = default)
        {
            if (_superseded && DeletedOnSupersededRead)
            {
                return Task.FromResult<ZarrRegistration?>(null);
            }

            if (_superseded && AfterSuperseded is not null && AfterSuperseded.Id == id)
            {
                return Task.FromResult<ZarrRegistration?>(AfterSuperseded);
            }

            return Task.FromResult(initial.FirstOrDefault(r => r.Id == id));
        }

        public Task<ZarrRegistration> RegisterAsync(ZarrRegistrationRequest request, CancellationToken cancellationToken = default)
        {
            RegisterCalls++;
            throw new InvalidOperationException("must not re-register an existing derived Zarr store");
        }

        public Task<bool> UnregisterAsync(long id, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<ZarrRegistration[]> ListByLayerAsync(int layerId, CancellationToken cancellationToken = default)
            => Task.FromResult(initial.Where(r => r.LayerId == layerId).ToArray());

        public Task<bool> UpdateMetadataAsync(ZarrMetadataUpdate update, CancellationToken cancellationToken = default)
        {
            Updated.Add((update.RegistrationId, update.Metadata));
            if (!UpdateSucceeds)
            {
                _superseded = true;
                return Task.FromResult(false);
            }

            return Task.FromResult(true);
        }

        public Task<bool> InvalidateMetadataIfRootVersionChangedAsync(ZarrRootVersionChange change, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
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
