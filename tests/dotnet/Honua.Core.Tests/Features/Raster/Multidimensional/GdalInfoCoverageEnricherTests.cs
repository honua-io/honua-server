// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Multidimensional.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster.Multidimensional;

public sealed class GdalInfoCoverageEnricherTests
{
    private const string GdalInfoJson =
        """
        {
          "size": [5, 4],
          "geoTransform": [-156.55, 0.1, 0.0, 20.85, 0.0, -0.1],
          "cornerCoordinates": {
            "upperLeft": [-156.55, 20.85],
            "lowerRight": [-156.05, 20.45]
          },
          "metadata": {
            "": {
              "NETCDF_DIM_EXTRA": "{time}",
              "time#standard_name": "time",
              "time#units": "hours since 2026-01-01 00:00:00",
              "NETCDF_DIM_time_VALUES": "{0,6,12}"
            }
          }
        }
        """;

    private static MultidimensionalCoverageMetadata BaseMetadata() => new()
    {
        Format = MultidimensionalCoverageFormat.NetCdf4,
        Srid = 4326,
        Extent = null,
        Resolution = (0d, 0d),
        Temporal = null,
        Vertical = null,
        Variables = new[]
        {
            new MultidimensionalCoverageVariable("sst", "Float32", Array.Empty<MultidimensionalCoverageDimension>(), null, "degC", null, null, null),
        },
    };

    [UnitTest]
    public void Enrich_FillsExtentAndResolution()
    {
        var enriched = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), GdalInfoJson);

        enriched.Resolution.X.Should().BeApproximately(0.1, 1e-9);
        enriched.Resolution.Y.Should().BeApproximately(0.1, 1e-9);

        enriched.Extent.Should().NotBeNull();
        var extent = enriched.Extent!.Value;
        extent.XMin.Should().BeApproximately(-156.55, 1e-9);
        extent.YMin.Should().BeApproximately(20.45, 1e-9);
        extent.XMax.Should().BeApproximately(-156.05, 1e-9);
        extent.YMax.Should().BeApproximately(20.85, 1e-9);
        extent.Srid.Should().Be(4326);
        enriched.YAxisAscending.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Enrich_PositivePixelHeight_RecordsAscendingYAxis()
    {
        var json = GdalInfoJson.Replace(
            "20.85, 0.0, -0.1", "20.45, 0.0, 0.1", StringComparison.Ordinal);

        var enriched = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), json);

        enriched.YAxisAscending.Should().BeTrue();
    }

    [UnitTest]
    public void Enrich_DecodesCfTemporalExtent()
    {
        var enriched = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), GdalInfoJson);

        enriched.Temporal.Should().NotBeNull();
        enriched.Temporal!.Start.Should().Be(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        enriched.Temporal.End.Should().Be(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        enriched.Temporal.StepCount.Should().Be(3);
        enriched.Vertical.Should().BeNull();
    }

    [UnitTest]
    public void Enrich_PreservesVariablesAndFormat()
    {
        var enriched = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), GdalInfoJson);

        enriched.Format.Should().Be(MultidimensionalCoverageFormat.NetCdf4);
        enriched.Variables.Should().ContainSingle().Which.Name.Should().Be("sst");
    }

    [UnitTheory]
    [InlineData("days since 1-1-1", "{0,9.96921e+36}")]
    [InlineData("days since 1-1-1", "{-1000000,10}")]
    [InlineData("hours since 2026-01-01 00:00:00", "{1e15,2e15}")]
    public void Enrich_OutOfRangeCfTime_LeavesScanReadableWithoutTemporalExtent(string units, string values)
    {
        var json = GdalInfoJson
            .Replace("hours since 2026-01-01 00:00:00", units, StringComparison.Ordinal)
            .Replace("{0,6,12}", values, StringComparison.Ordinal);

        var enriched = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), json);

        enriched.Extent.Should().NotBeNull();
        enriched.Temporal.Should().BeNull();
    }

    [UnitTest]
    public void Enrich_ToleratesEmptyOrInvalidJson()
    {
        var baseMetadata = BaseMetadata();

        GdalInfoCoverageEnricher.Enrich(baseMetadata, "").Should().BeSameAs(baseMetadata);
        GdalInfoCoverageEnricher.Enrich(baseMetadata, "not json").Should().BeSameAs(baseMetadata);

        var verticalSource = GdalInfoCoverageEnricher.Enrich(baseMetadata, "{}");
        verticalSource.Extent.Should().BeNull();
        verticalSource.Temporal.Should().BeNull();
    }

    [UnitTest]
    public void Enrich_ZarrDimensionMetadata_DecodesFixtureGrid()
    {
        // gdalinfo -json on the derived Zarr (the container path that does not need
        // userfaultfd). Two time bands, cell centers half a pixel inside the extent.
        const string zarrInfo = """
        {
          "size": [4, 4],
          "geoTransform": [-122.525, 0.05, 0, 37.675, 0, 0.05],
          "cornerCoordinates": {
            "upperLeft": [-122.525, 37.675],
            "lowerRight": [-122.325, 37.875]
          },
          "bands": [
            {
              "type": "Float32",
              "noDataValue": -9999,
              "minimum": 11,
              "maximum": 25,
              "mean": 18,
              "stdDev": 4,
              "metadata": { "": { "DIM_time_VALUE": "0", "DIM_time_UNIT": "hours since 2024-01-01 00:00:00" } }
            },
            {
              "type": "Float32",
              "noDataValue": -9999,
              "minimum": 21,
              "maximum": 35,
              "mean": 28,
              "stdDev": 3,
              "metadata": { "": { "DIM_time_VALUE": "24", "DIM_time_UNIT": "hours since 2024-01-01 00:00:00" } }
            }
          ]
        }
        """;

        var enriched = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), zarrInfo);

        var extent = enriched.Extent ?? throw new InvalidOperationException("Coverage extent was not enriched.");
        extent.XMin.Should().BeApproximately(-122.525, 1e-9);
        extent.YMin.Should().BeApproximately(37.675, 1e-9);
        extent.XMax.Should().BeApproximately(-122.325, 1e-9);
        extent.YMax.Should().BeApproximately(37.875, 1e-9);
        enriched.Resolution.X.Should().BeApproximately(0.05, 1e-9);
        enriched.Resolution.Y.Should().BeApproximately(0.05, 1e-9);
        enriched.YAxisAscending.Should().BeTrue();
        enriched.Temporal.Should().NotBeNull();
        enriched.Temporal!.Start.Should().Be(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        enriched.Temporal.End.Should().Be(new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero));
        enriched.Temporal.StepCount.Should().Be(2);
        enriched.Statistics.Should().NotBeNull();
        enriched.Statistics!.Minimum.Should().Be(11);
        enriched.Statistics.Maximum.Should().Be(35);
        enriched.Statistics.Mean.Should().Be(23);
        enriched.Statistics.StandardDeviation.Should().BeNull("two bands do not yield one standard deviation");
    }

    [UnitTest]
    public void Enrich_PackedBand_ReportsStatisticsInPhysicalUnits()
    {
        const string packedInfo =
            """{"bands":[{"scale":-0.5,"offset":270,"minimum":10,"maximum":40,"mean":20,"stdDev":4}]}""";

        var statistics = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), packedInfo).Statistics;

        statistics.Should().Be(new CoverageSampleStatistics(Minimum: 250, Maximum: 265, Mean: 260, StandardDeviation: 2));
    }

    [UnitTest]
    public void Enrich_IrregularCfTimeValues_PreservesStoredInstants()
    {
        const string irregularJson = """
            {
              "metadata": {
                "": {
                  "NETCDF_DIM_EXTRA": "{time}",
                  "time#units": "days since 2000-01-01 00:00:00",
                  "NETCDF_DIM_time_VALUES": "{0,7305,7671}"
                }
              }
            }
            """;

        var temporal = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), irregularJson).Temporal;

        temporal.Should().NotBeNull();
        temporal!.Start.Should().Be(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        temporal.End.Should().Be(new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero));
        temporal.StepCount.Should().Be(3);
        temporal.StoredInstants.Should().Equal(
            new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [UnitTest]
    public void Enrich_IrregularBandCfTimeValues_PreservesStoredInstants()
    {
        const string bandJson = """
            {
              "bands": [
                { "metadata": { "": { "DIM_time_VALUE": "0", "DIM_time_UNIT": "days since 2000-01-01 00:00:00" } } },
                { "metadata": { "": { "DIM_time_VALUE": "7305", "DIM_time_UNIT": "days since 2000-01-01 00:00:00" } } },
                { "metadata": { "": { "DIM_time_VALUE": "7671", "DIM_time_UNIT": "days since 2000-01-01 00:00:00" } } }
              ]
            }
            """;

        var temporal = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), bandJson).Temporal;

        temporal.Should().NotBeNull();
        temporal!.StoredInstants.Should().Equal(
            new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [UnitTest]
    public void Enrich_IrregularBandIsoDates_PreservesStoredInstants()
    {
        const string bandJson = """
            {
              "bands": [
                { "metadata": { "": { "DIM_time_VALUE": "2000-01-01T00:00:00Z" } } },
                { "metadata": { "": { "DIM_time_VALUE": "2020-01-01T00:00:00Z" } } },
                { "metadata": { "": { "DIM_time_VALUE": "2021-01-01T00:00:00Z" } } }
              ]
            }
            """;

        var temporal = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), bandJson).Temporal;

        temporal.Should().NotBeNull();
        temporal!.StoredInstants.Should().Equal(
            new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [UnitTest]
    public void Enrich_DescendingBandIsoDates_PreservesStorageOrder()
    {
        const string bandJson = """
            {
              "bands": [
                { "metadata": { "": { "DIM_time_VALUE": "2021-01-01T00:00:00Z" } } },
                { "metadata": { "": { "DIM_time_VALUE": "2020-01-01T00:00:00Z" } } },
                { "metadata": { "": { "DIM_time_VALUE": "2000-01-01T00:00:00Z" } } }
              ]
            }
            """;

        var temporal = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), bandJson).Temporal;

        temporal.Should().NotBeNull();
        temporal!.Start.Should().Be(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        temporal.End.Should().Be(new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero));
        temporal.StoredInstants.Should().Equal(
            new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [UnitTheory]
    [InlineData("noleap")]
    [InlineData("360_day")]
    public void Enrich_NonGregorianCfCalendar_LeavesTemporalExtentUnset(string calendar)
    {
        var netcdfJson = $$$$"""{"metadata":{"":{"NETCDF_DIM_EXTRA":"{time}","time#units":"days since 2000-01-01 00:00:00","time#calendar":"{{{{calendar}}}}","NETCDF_DIM_time_VALUES":"{0,30,60}"}}}""";
        const string bandJson = """{"bands":[{"metadata":{"":{"DIM_time_VALUE":"0","DIM_time_UNIT":"days since 2000-01-01 00:00:00"}}},{"metadata":{"":{"DIM_time_VALUE":"30","DIM_time_UNIT":"days since 2000-01-01 00:00:00"}}}]}""";
        var baseWithCalendar = BaseMetadata() with
        {
            Conventions = new MultidimensionalCoverageConventions
            {
                Temporal = new MultidimensionalTemporalConvention { CoordinateName = "time", Units = "days since 2000-01-01 00:00:00", Calendar = calendar },
            },
        };

        var fromNetcdf = GdalInfoCoverageEnricher.Enrich(BaseMetadata(), netcdfJson);
        fromNetcdf.Temporal.Should().BeNull();
        fromNetcdf.Vertical.Should().BeNull();

        var fromBands = GdalInfoCoverageEnricher.Enrich(baseWithCalendar, bandJson);
        fromBands.Temporal.Should().BeNull();
        fromBands.Vertical.Should().BeNull();
    }
}
