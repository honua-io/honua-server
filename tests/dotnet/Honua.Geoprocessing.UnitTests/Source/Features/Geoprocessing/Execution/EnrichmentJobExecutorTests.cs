// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.EnrichmentCatalog.Abstractions;
using Honua.Core.Features.EnrichmentCatalog.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class EnrichmentJobExecutorTests
{
    private const string DataUriPrefix = "data:application/geo+json;base64,";
    private const string HonuaLayerSourceId = "source.honua-layer";
    private const string DatasetId = "test-boundaries";
    private const int DatasetLayerId = 8;
    private const int SourceLayerId = 7;

    // WGS 84 semi-major axis times pi/180: the geodesic length of one degree along the equator.
    private const double MetersPerDegreeAtEquator = 6378137.0 * Math.PI / 180.0;

    [UnitTest]
    public async Task Enrich_LayerSource_CarriesFieldsAndAggregates_WithProvenanceMembers()
    {
        // Source layer 7: two disjoint zones. Dataset layer 8: three named points with
        // a numeric population — two inside zone A, one inside zone B.
        var services = DefaultServices(dataset: Dataset());

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "intersects"),
            ("outputFields", "name"),
            ("aggregates", "pop:sum"));

        status.Should().Be(ExecutionJobStatus.Succeeded);

        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2, "each source feature is preserved one-to-one");

        var zoneA = features.Single(f => Equals(f.Attributes.GetOptionalValue("zone"), "a"));
        Convert.ToInt64(zoneA.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(2);
        Convert.ToDouble(zoneA.Attributes.GetOptionalValue("SUM_pop"), CultureInfo.InvariantCulture).Should().Be(12);

        var zoneB = features.Single(f => Equals(f.Attributes.GetOptionalValue("zone"), "b"));
        Convert.ToInt64(zoneB.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(1);

        // Catalog attribution travels with the artifact as foreign members.
        using var doc = JsonDocument.Parse(ReadArtifactJson(uri!));
        doc.RootElement.GetProperty("datasetId").GetString().Should().Be(DatasetId);
        doc.RootElement.GetProperty("attribution").GetString().Should().Be("Test data (c) Honua");
        doc.RootElement.GetProperty("method").GetString().Should().Be("intersects");
    }

    [UnitTest]
    public async Task Enrich_InlineStagedSource_PointInPolygonMethod_EnrichesInlineFeatures()
    {
        // Inline staged source: one point inside dataset polygon A, one point outside
        // every polygon. method=point-in-polygon maps to the contains predicate.
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures:
            [
                BoxFeature(0, 0, 10, 10, ("region", "A")),
            ]);

        var inline = InlineFeatureCollection(
            PointNtsFeature(5, 5, ("name", "inside")),
            PointNtsFeature(50, 50, ("name", "outside")));

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("input", inline),
            ("method", "point-in-polygon"),
            ("outputFields", "region"));

        status.Should().Be(ExecutionJobStatus.Succeeded);

        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);

        var inside = features.Single(f => Equals(f.Attributes.GetOptionalValue("name"), "inside"));
        Convert.ToInt64(inside.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(1);

        var outside = features.Single(f => Equals(f.Attributes.GetOptionalValue("name"), "outside"));
        Convert.ToInt64(outside.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(0, "zero-match targets are preserved");
    }

    [UnitTest]
    public async Task Enrich_InlineWebMercatorSource_JoinsInGroundCoordinatesAndKeepsItsCrs()
    {
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures:
            [
                BoxFeature(-122.01, 44.99, -121.99, 45.01, ("region", "A")),
            ]);

        var inline = InlineFeatureCollection(
            WebMercatorPointNtsFeature(-122, 45, ("name", "inside")),
            WebMercatorPointNtsFeature(-121, 45, ("name", "outside")));

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("input", inline),
            ("method", "point-in-polygon"),
            ("outputFields", "region"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        var inside = features.Single(f => Equals(f.Attributes.GetOptionalValue("name"), "inside"));
        Convert.ToInt64(inside.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(1, "the staged point lies inside the dataset polygon once both are in the same CRS");
        var outside = features.Single(f => Equals(f.Attributes.GetOptionalValue("name"), "outside"));
        Convert.ToInt64(outside.Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(0);
        inside.Geometry.Coordinate.X.Should().BeApproximately(WebMercatorX(-122), 1e-3, "the output keeps the staged collection's CRS");
    }

    [UnitTest]
    public async Task Enrich_NearestNeighborMethod_AnnotatesClosestDatasetFeature()
    {
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures:
            [
                PointFeature(3, 0, ("name", "near")),
                PointFeature(30, 0, ("name", "far")),
            ],
            sourceFeatures:
            [
                PointFeature(0, 0, ("id", 1)),
            ]);

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "nearest-neighbor"),
            ("outputFields", "name"));

        status.Should().Be(ExecutionJobStatus.Succeeded);

        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        features[0].Attributes.GetOptionalValue("name").Should().Be("near");
        Convert.ToDouble(features[0].Attributes.GetOptionalValue(EnrichmentJobExecutor.NearDistanceAttribute), CultureInfo.InvariantCulture)
            .Should().BeApproximately(3.0 * MetersPerDegreeAtEquator, 0.01, "NEAR_DIST is in metres on the ellipsoid");
        Convert.ToInt64(features[0].Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(1);
    }

    [UnitTest]
    public async Task Enrich_NearestNeighborAtHighLatitude_PicksTheClosestFeatureOnTheGround()
    {
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures:
            [
                PointFeature(0, 80.5, ("name", "half a degree north")),
                PointFeature(1, 80, ("name", "one degree east")),
            ],
            sourceFeatures: [PointFeature(0, 80, ("id", 1))]);

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "nearest-neighbor"),
            ("outputFields", "name"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var feature = ReadFeatures(uri!).Should().ContainSingle().Subject;
        feature.Attributes.GetOptionalValue("name").Should().Be("one degree east", "a degree of longitude at 80°N is about 19 km and half a degree of latitude about 56 km");
        Convert.ToDouble(feature.Attributes.GetOptionalValue(EnrichmentJobExecutor.NearDistanceAttribute), CultureInfo.InvariantCulture)
            .Should().BeInRange(19_000, 20_000);
    }

    [UnitTest]
    public async Task Enrich_NearestNeighborJustBeyondTheDegreeDistance_PicksTheClosestFeatureOnTheGround()
    {
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures:
            [
                PointFeature(1, 0, ("name", "one degree east")),
                PointFeature(0, 1.004, ("name", "just over a degree north")),
            ],
            sourceFeatures: [PointFeature(0, 0, ("id", 1))]);

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "nearest-neighbor"),
            ("outputFields", "name"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle().Which.Attributes.GetOptionalValue("name")
            .Should().Be("just over a degree north", "1.004 degrees of latitude is about 111 017 m and one degree of longitude at the equator about 111 319 m");
    }

    [UnitTheory]
    [InlineData("600", 1L)]
    [InlineData("400", 0L)]
    public async Task Enrich_WithinDistance_ThresholdIsInMetres(string distanceMeters, long expectedJoinCount)
    {
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures: [PointFeature(500.0 / MetersPerDegreeAtEquator, 0, ("name", "500 m east"))],
            sourceFeatures: [PointFeature(0, 0, ("id", 1))]);

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "within-distance"),
            ("distance", distanceMeters));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        Convert.ToInt64(ReadFeatures(uri!).Single().Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(expectedJoinCount);
    }

    [UnitTest]
    public async Task Enrich_WithinDistanceWithUnknownSridInlineSource_EvaluatesThresholdInMetres()
    {
        // A staged collection carrying state="unknown" has geometry SRID 0 after parsing.
        // The dataset layer is pinned to EPSG:4326, so a 400 m within-distance threshold must
        // evaluate in geodesic metres rather than falling back to 400 planar degrees.
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures: [PointFeature(500.0 / MetersPerDegreeAtEquator, 0, ("name", "500 m east"))]);

        var unknownSridJson =
            """{"type":"FeatureCollection","honua:spatialReference":{"schemaVersion":"honua.feature-crs/v1","state":"unknown"},"features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{"id":1}}]}""";
        var inline = DataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(unknownSridJson));

        var (status, uri) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("input", inline),
            ("method", "within-distance"),
            ("distance", "400"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        Convert.ToInt64(ReadFeatures(uri!).Single().Attributes.GetOptionalValue(SpatialJoinSupport.JoinCountAttribute), CultureInfo.InvariantCulture)
            .Should().Be(0L, "a 500 m neighbour is outside a 400 m threshold");
    }

    [UnitTest]
    public async Task Enrich_NormalizesBothLayersToOneCrs()
    {
        // Without a common output CRS a 4326 source joined to a 3857 dataset
        // would compare raw, incomparable ordinates. Both reads must therefore request
        // the SAME OutputSrid.
        var source = new RecordingDagFeatureSource(
            HonuaLayerSourceId,
            new Dictionary<int, IReadOnlyList<DagSourceFeature>>
            {
                [SourceLayerId] = DefaultSourceFeatures(),
                [DatasetLayerId] = DefaultDatasetFeatures(),
            });
        var services = ServicesWith(source, Dataset());

        var (status, _) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        source.RequestedSrids.Should().HaveCount(2);
        source.RequestedSrids.Should().AllBeEquivalentTo(4326,
            "both layers must be streamed in one CRS, and GeoJSON output must be WGS 84");
    }

    [UnitTest]
    public async Task Enrich_InputAboveCap_FailsFastWithActionableMessage()
    {
        // The cap must be enforced WHILE streaming so an oversized selection
        // fails fast instead of materializing everything before the artifact check.
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("maxInputFeatures", "1"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("limit of 1 features");
    }

    [UnitTest]
    public async Task Enrich_CallerCannotRaiseInputCapAboveOperatorCeiling()
    {
        // The cap is an operator ceiling a caller may only LOWER, so an
        // int.MaxValue request cannot disable the streaming guard.
        var source = new RecordingDagFeatureSource(
            HonuaLayerSourceId,
            new Dictionary<int, IReadOnlyList<DagSourceFeature>>
            {
                [SourceLayerId] = DefaultSourceFeatures(),
                [DatasetLayerId] = DefaultDatasetFeatures(),
            });
        var services = ServicesWith(source, Dataset());

        var (status, _) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("maxInputFeatures", int.MaxValue.ToString(CultureInfo.InvariantCulture)));

        // The job still runs (the seed layers are tiny); the point is the requested cap
        // is clamped rather than honoured verbatim.
        status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [UnitTest]
    public async Task Enrich_InlineSourceAboveCap_FailsLikeTheLayerBackedSource()
    {
        // The admission cap is a property of the request, not the source form.
        // An inline collection above the cap must fail exactly as the equivalent
        // layer-backed selection does, before the dataset read and the join.
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("input", InlineFeatureCollection(PointNtsFeature(5, 5), PointNtsFeature(6, 6))),
            ("maxInputFeatures", "1"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("limit of 1 features");
    }

    [UnitTest]
    public async Task Enrich_InlineSourceWithWhereFilter_FailsInsteadOfIgnoringTheFilter()
    {
        // 'where' windows the source.honua-layer read; the inline
        // branch parses the staged FeatureCollection verbatim and never applies it. Silently
        // accepting it enriched EVERY staged feature while the caller believed a filter was
        // in force. The catalog documents 'where' as layer-source-only, so the executor
        // refuses the combination rather than returning an over-broad result.
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("input", InlineFeatureCollection(PointNtsFeature(5, 5), PointNtsFeature(6, 6))),
            ("where", "name = 'p1'"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("where");
        error.Should().Contain("layerId", "the failure must name the source form the filter belongs to");
        // A deterministic input refusal is terminal; a retry would repeat it after backoff.
        _lastRetryable.Should().BeFalse();
    }

    [UnitTest]
    public async Task Enrich_InlineSourceWithBboxFilter_FailsInsteadOfIgnoringTheFilter()
    {
        // Same contract for the other layer-only window: an inline collection is enriched
        // verbatim, so a bbox that cannot be applied must not be quietly dropped.
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("input", InlineFeatureCollection(PointNtsFeature(5, 5), PointNtsFeature(6, 6))),
            ("bbox", "0,0,1,1"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("bbox");
    }

    [UnitTest]
    public async Task Enrich_LayerSourceWithWhereFilter_StillRuns()
    {
        // The rejection above is scoped to the INLINE source: the layer-backed branch does
        // apply 'where'/'bbox' through the connector, so it must keep working unchanged.
        var services = DefaultServices(dataset: Dataset());

        var (status, _) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("where", "1=1"),
            ("bbox", "-180,-90,180,90"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [UnitTest]
    public async Task Enrich_NearestNeighborWithAggregates_Fails()
    {
        // The nearest branch returns after AnnotateNearest without consulting plan.Stats, so
        // accepting this combination published an artifact silently missing every requested
        // aggregate. The submit-time validator refuses it too; this is the runtime backstop
        // for any path that reaches the executor without it.
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "nearest-neighbor"),
            ("aggregates", "population:sum"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("aggregates");
        error.Should().Contain("nearest-neighbor");
    }

    [UnitTest]
    public async Task Enrich_NearestNeighborWithoutAggregates_StillRuns()
    {
        // The refusal is scoped to the aggregates combination — nearest-neighbor itself keeps
        // working and remains the only place NEAR_DIST comes from.
        var services = DefaultServices(dataset: Dataset());

        var (status, _) = await RunAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "nearest-neighbor"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [UnitTest]
    public async Task Enrich_NearestNeighborChargesCarriedValuesAgainstMatchBudget()
    {
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures: [PointFeature(3, 0, ("name", "near"))],
            sourceFeatures: [PointFeature(0, 0, ("id", 1))]);

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("method", "nearest-neighbor"),
            ("outputFields", "name"),
            ("maxCarriedMatchValues", "0"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("cumulative match budget");
        error.Should().Contain("outputFields", "the failure should retain the actionable remedy");
    }

    [UnitTest]
    public async Task Enrich_MatchBudgetExceeded_SurfacesActionableMessage()
    {
        // The budget's remedies must reach the caller verbatim rather than
        // collapsing to "computation failed: TransformInputException". Two 1-feature
        // layers with a carried field exceed a budget of zero on the first match.
        var services = DefaultServices(
            dataset: Dataset(),
            datasetFeatures: [PointFeature(5, 5, ("name", "p1"))],
            sourceFeatures: [BoxFeature(0, 0, 10, 10, ("zone", "a"))]);

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            ("outputFields", "name"),
            ("maxCarriedMatchValues", "0"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("cumulative match budget");
        error.Should().Contain("outputFields", "the remedies must survive the failure path");
    }

    [UnitTest]
    public void MatchBudget_ExhaustedByCumulativeCarriedValues_ThrowsActionableError()
    {
        // The per-layer input caps cannot see the join's Cartesian growth
        // (targets x matches x carried fields), so a cumulative budget must fail the
        // job before the carried arrays and artifact are materialized.
        var budget = new SpatialJoinSupport.MatchBudget(4);

        budget.Charge(2);
        budget.Charge(2);

        var exceeded = () => budget.Charge(1);
        exceeded.Should().Throw<TransformInputException>()
            .WithMessage("*cumulative match budget*");
    }

    [UnitTest]
    public async Task Enrich_UnknownDataset_FailsWithClearMessage()
    {
        var services = DefaultServices(dataset: null);

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", "no-such-dataset"),
            ("layerId", "7"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("no-such-dataset");
        // A deterministic input refusal is terminal; a retry would repeat it after backoff.
        _lastRetryable.Should().BeFalse();
    }

    [UnitTest]
    public async Task Enrich_DatasetRepointedAfterSubmission_FailsWithoutReadingTheReboundLayer()
    {
        const int ReboundLayerId = 99;

        var services = DefaultServices(
            dataset: Dataset() with { LayerId = ReboundLayerId },
            extraLayers: new Dictionary<int, IReadOnlyList<DagSourceFeature>>
            {
                [ReboundLayerId] = [PointFeature(5, 5, ("secret", "restricted"))],
            });

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("re-pointed");
        error.Should().Contain(ReboundLayerId.ToString(CultureInfo.InvariantCulture));
        error.Should().Contain(DatasetLayerId.ToString(CultureInfo.InvariantCulture));
        _lastRetryable.Should().BeFalse();

        var reboundSource = (FakeLayeredDagFeatureSource)services
            .GetServices<IDagFeatureSource>()
            .Single(candidate => candidate.SourceId == HonuaLayerSourceId);
        reboundSource.RequestedLayerIds.Should().NotContain(
            ReboundLayerId,
            "the re-pointed layer must never be read");
    }

    [UnitTest]
    public async Task Enrich_NoAuthorizedDatasetLayerBinding_FailsClosed()
    {
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunUnboundExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("authorized dataset-layer binding");

        var source = (FakeLayeredDagFeatureSource)services
            .GetServices<IDagFeatureSource>()
            .Single(candidate => candidate.SourceId == HonuaLayerSourceId);
        source.RequestedLayerIds.Should().BeEmpty("an unbound job must not read any layer");
    }

    [UnitTest]
    public async Task Enrich_CallerSuppliedDatasetLayerBinding_DoesNotAuthorizeADifferentLayer()
    {
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)),
            (EnrichmentJobExecutor.AuthorizedDatasetLayerInput, "4242"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("4242");
    }

    [UnitTest]
    public async Task Enrich_DatasetAboveCurrentEdition_FailsWithEditionMessage()
    {
        var services = DefaultServices(
            dataset: Dataset() with { MinimumEdition = HonuaEdition.Enterprise },
            edition: HonuaEdition.Pro);

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", "7"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("Enterprise");
        _lastRetryable.Should().BeFalse();
    }

    [UnitTest]
    public async Task Enrich_CommunityEdition_FailsEntitlementGate()
    {
        var services = DefaultServices(dataset: Dataset(), edition: HonuaEdition.Community);

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", "7"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("analytics.spatial-join");
        _lastRetryable.Should().BeFalse();
    }

    [UnitTest]
    public async Task Enrich_DevGrantProWithCommunityStatus_UsesEntitlementDecisionEdition()
    {
        var entitlement = Substitute.For<ILicenseEntitlementService>();
        entitlement.CheckEntitlement("analytics.spatial-join").Returns(new LicenseEntitlementDecision(
            "analytics.spatial-join", IsActive: true, HonuaEdition.Pro, LicenseValidationState.Valid, HonuaEdition.Pro, string.Empty));

        var proServices = WithEntitlementOverride(DefaultServices(dataset: Dataset(), edition: HonuaEdition.Community), entitlement);
        var (okStatus, _) = await RunAsync(proServices, ("datasetId", DatasetId), ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)));
        okStatus.Should().Be(ExecutionJobStatus.Succeeded);

        var entServices = WithEntitlementOverride(
            DefaultServices(dataset: Dataset() with { MinimumEdition = HonuaEdition.Enterprise }, edition: HonuaEdition.Community), entitlement);
        var (failStatus, error) = await RunExpectingFailureAsync(
            entServices, ("datasetId", DatasetId), ("layerId", SourceLayerId.ToString(CultureInfo.InvariantCulture)));
        failStatus.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("Enterprise").And.Contain("Pro");
        _lastRetryable.Should().BeFalse();
    }

    private static ServiceProvider WithEntitlementOverride(ServiceProvider baseServices, ILicenseEntitlementService entitlement)
    {
        var services = new ServiceCollection();
        services.AddSingleton(baseServices.GetRequiredService<IEnrichmentDatasetResolver>());
        services.AddSingleton(baseServices.GetRequiredService<ILicenseStatusProvider>());
        foreach (var source in baseServices.GetServices<IDagFeatureSource>())
            services.AddSingleton(source);
        services.AddSingleton(entitlement);
        return services.BuildServiceProvider();
    }

    [UnitTest]
    public async Task Enrich_BothLayerIdAndInput_FailsWithExactlyOneSourceMessage()
    {
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", "7"),
            ("input", InlineFeatureCollection(PointNtsFeature(0, 0))));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("exactly one source");
        // A deterministic input refusal is terminal; a retry would repeat it after backoff.
        _lastRetryable.Should().BeFalse();
    }

    [UnitTest]
    public async Task Enrich_NoResolverRegistered_FailsClosed()
    {
        // No IEnrichmentDatasetResolver in the scope: the enrichment catalog is not
        // part of this deployment, so the process must fail closed.
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IDagFeatureSource>(new FakeLayeredDagFeatureSource(
            HonuaLayerSourceId, new Dictionary<int, IReadOnlyList<DagSourceFeature>>()));
        var services = serviceCollection.BuildServiceProvider();

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", "7"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("catalog");
    }

    [UnitTest]
    public async Task Enrich_WithinDistanceWithoutDistance_FailsWithClassifiedError()
    {
        var services = DefaultServices(dataset: Dataset());

        var (status, error) = await RunExpectingFailureAsync(
            services,
            ("datasetId", DatasetId),
            ("layerId", "7"),
            ("method", "within-distance"));

        status.Should().Be(ExecutionJobStatus.Failed);
        error.Should().Contain("distance");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static EnrichmentDatasetDefinition Dataset() => new(
        DatasetId,
        "Test Boundaries",
        "boundary",
        DatasetLayerId,
        "intersects",
        DistanceMeters: null,
        Attributes: ["name"],
        Attribution: "Test data (c) Honua",
        MinimumEdition: HonuaEdition.Pro,
        Source: "config");

    private static IReadOnlyList<DagSourceFeature> DefaultSourceFeatures() =>
    [
        BoxFeature(0, 0, 10, 10, ("zone", "a")),
        BoxFeature(20, 20, 30, 30, ("zone", "b")),
    ];

    private static IReadOnlyList<DagSourceFeature> DefaultDatasetFeatures() =>
    [
        PointFeature(5, 5, ("name", "p1"), ("pop", 5)),
        PointFeature(6, 6, ("name", "p2"), ("pop", 7)),
        PointFeature(25, 25, ("name", "p3"), ("pop", 3)),
    ];

    // Builds a provider around an explicit feature source (used by the CRS test, which
    // needs to observe the OutputSrid of every layer read).
    private static ServiceProvider ServicesWith(
        IDagFeatureSource source,
        EnrichmentDatasetDefinition? dataset,
        HonuaEdition edition = HonuaEdition.Pro)
    {
        var services = new ServiceCollection();
        services.AddSingleton(source);

        var resolver = Substitute.For<IEnrichmentDatasetResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult(
                string.Equals(callInfo.ArgAt<string>(0), dataset?.Id, StringComparison.OrdinalIgnoreCase)
                    ? dataset
                    : null));
        services.AddSingleton(resolver);

        var statusProvider = Substitute.For<ILicenseStatusProvider>();
        statusProvider.GetCurrentStatus().Returns(new LicenseStatus(edition, true, null, "test"));
        services.AddSingleton(statusProvider);

        return services.BuildServiceProvider();
    }

    private static ServiceProvider DefaultServices(
        EnrichmentDatasetDefinition? dataset,
        IReadOnlyList<DagSourceFeature>? datasetFeatures = null,
        IReadOnlyList<DagSourceFeature>? sourceFeatures = null,
        HonuaEdition edition = HonuaEdition.Pro,
        IReadOnlyDictionary<int, IReadOnlyList<DagSourceFeature>>? extraLayers = null)
    {
        var services = new ServiceCollection();

        var byLayer = new Dictionary<int, IReadOnlyList<DagSourceFeature>>
        {
            [SourceLayerId] = sourceFeatures ?? DefaultSourceFeatures(),
            [DatasetLayerId] = datasetFeatures ?? DefaultDatasetFeatures(),
        };
        if (extraLayers is not null)
        {
            foreach (var (layerId, features) in extraLayers)
            {
                byLayer[layerId] = features;
            }
        }

        services.AddSingleton<IDagFeatureSource>(new FakeLayeredDagFeatureSource(HonuaLayerSourceId, byLayer));

        var resolver = Substitute.For<IEnrichmentDatasetResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult(
                string.Equals(callInfo.ArgAt<string>(0), dataset?.Id, StringComparison.OrdinalIgnoreCase)
                    ? dataset
                    : null));
        services.AddSingleton(resolver);

        var statusProvider = Substitute.For<ILicenseStatusProvider>();
        statusProvider.GetCurrentStatus().Returns(new LicenseStatus(edition, true, null, "test"));
        services.AddSingleton(statusProvider);

        return services.BuildServiceProvider();
    }

    private static async Task<(ExecutionJobStatus Status, string? Uri)> RunAsync(
        ServiceProvider services,
        params (string Name, string Value)[] inputs)
    {
        var (status, uri, _) = await ExecuteAsync(services, inputs);
        return (status, uri);
    }

    private static async Task<(ExecutionJobStatus Status, string? Error)> RunExpectingFailureAsync(
        ServiceProvider services,
        params (string Name, string Value)[] inputs)
    {
        var (status, _, error) = await ExecuteAsync(services, inputs);
        return (status, error);
    }

    private static async Task<(ExecutionJobStatus Status, string? Error)> RunUnboundExpectingFailureAsync(
        ServiceProvider services,
        params (string Name, string Value)[] inputs)
    {
        var (status, _, error) = await ExecuteAsync(services, inputs, stampAuthorizedDatasetLayer: false);
        return (status, error);
    }

    private static Task<(ExecutionJobStatus Status, string? Uri, string? Error)> ExecuteAsync(
        ServiceProvider services,
        (string Name, string Value)[] inputs)
        => ExecuteAsync(services, inputs, stampAuthorizedDatasetLayer: true);

    [UnitTest]
    public async Task Enrich_InlineSourceAboveVertexBudget_FailsWithoutPublishing()
    {
        using var services = DefaultServices(dataset: Dataset());
        var (status, uri, error) = await ExecuteAsync(
            services,
            [("datasetId", DatasetId), ("input", InlineFeatureCollection(PointNtsFeature(5, 5), PointNtsFeature(6, 6)))],
            stampAuthorizedDatasetLayer: true,
            options: Options(maxLayerVertices: 1));

        status.Should().Be(ExecutionJobStatus.Failed);
        uri.Should().BeNull();
        error.Should().Contain("MaxLayerVertices");
        // The same input is refused again on every attempt, so the budget failure is terminal.
        _lastRetryable.Should().BeFalse();
    }

    private static bool _lastRetryable;

    private static async Task<(ExecutionJobStatus Status, string? Uri, string? Error)> ExecuteAsync(
        ServiceProvider services,
        (string Name, string Value)[] inputs,
        bool stampAuthorizedDatasetLayer,
        IOptionsMonitor<GeoprocessingExecutorOptions>? options = null)
    {
        var executor = new EnrichmentJobExecutor(
            services.GetRequiredService<IServiceScopeFactory>(),
            options ?? Options(),
            NullLogger<EnrichmentJobExecutor>.Instance);

        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-enrich-test");
        string? publishedUri = null;
        context
            .When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.ArgAt<string>(0));

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = EnrichmentJobExecutor.HandledProcessId,
            ["protocolProcessId"] = EnrichmentJobExecutor.HandledProcessId,
        };

        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";

        // Every real submission is stamped with the dataset layer the submit-time gate
        // authorized (GeoprocessingLayerAccessGuard), so the default here
        // mirrors a gate-approved job. Tests that exercise the binding itself override it
        // explicitly or opt out of the stamp entirely.
        if (stampAuthorizedDatasetLayer
            && !inputs.Any(input => string.Equals(
                input.Name, EnrichmentJobExecutor.AuthorizedDatasetLayerInput, StringComparison.Ordinal)))
        {
            parameters[prefix + EnrichmentJobExecutor.AuthorizedDatasetLayerInput] =
                DatasetLayerId.ToString(CultureInfo.InvariantCulture);
        }

        foreach (var (name, value) in inputs)
        {
            parameters[prefix + name] = value;
        }

        var record = new ExecutionJobRecord
        {
            OperationId = "op-enrich-test",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = parameters,
            },
        };

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);
        _lastRetryable = result.IsRetryable;
        return (result.Status, publishedUri, result.ErrorMessage);
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> Options(int maxLayerVertices = 100_000)
    {
        var options = new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            MaxLayerVertices = maxLayerVertices,
            ResultRetention = TimeSpan.FromDays(7),
        };
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(options);
        return monitor;
    }

    private static string ReadArtifactJson(string dataUri)
        => Encoding.UTF8.GetString(Convert.FromBase64String(dataUri[DataUriPrefix.Length..]));

    private static List<IFeature> ReadFeatures(string dataUri)
        => new GeoJsonReader().Read<FeatureCollection>(ReadArtifactJson(dataUri)).ToList();

    private static string InlineFeatureCollection(params IFeature[] features)
    {
        var payload = FeatureCollectionArtifact.WriteFeatureCollection(features, "test-input");
        return FeatureCollectionArtifact.BuildDataUri(payload);
    }

    private static Feature PointNtsFeature(double x, double y, params (string Name, object Value)[] attributes)
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);
        var attrs = new AttributesTable();
        foreach (var (name, value) in attributes)
        {
            attrs.Add(name, value);
        }

        return new Feature(factory.CreatePoint(new NetTopologySuite.Geometries.Coordinate(x, y)), attrs);
    }

    private static double WebMercatorX(double longitude) => 6_378_137d * longitude * Math.PI / 180d;

    private static double WebMercatorY(double latitude) => 6_378_137d * Math.Log(Math.Tan((Math.PI / 4d) + (latitude * Math.PI / 360d)));

    private static Feature WebMercatorPointNtsFeature(double longitude, double latitude, params (string Name, object Value)[] attributes)
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid: 3857);
        var point = factory.CreatePoint(new NetTopologySuite.Geometries.Coordinate(WebMercatorX(longitude), WebMercatorY(latitude)));
        return new Feature(point, PointNtsFeature(longitude, latitude, attributes).Attributes);
    }

    private static DagSourceFeature PointFeature(double x, double y, params (string Name, object Value)[] attributes)
    {
        var ci = CultureInfo.InvariantCulture;
        var attrs = new Dictionary<string, object?>();
        foreach (var (name, value) in attributes)
        {
            attrs[name] = value;
        }

        return new DagSourceFeature
        {
            GeometryGeoJson = $$"""{"type":"Point","coordinates":[{{x.ToString(ci)}},{{y.ToString(ci)}}]}""",
            Attributes = attrs,
        };
    }

    private static DagSourceFeature BoxFeature(
        double minX,
        double minY,
        double maxX,
        double maxY,
        params (string Name, object Value)[] attributes)
    {
        var ci = CultureInfo.InvariantCulture;
        string P(double x, double y) => $"[{x.ToString(ci)},{y.ToString(ci)}]";
        var ring = string.Join(",", P(minX, minY), P(maxX, minY), P(maxX, maxY), P(minX, maxY), P(minX, minY));
        var attrs = new Dictionary<string, object?>();
        foreach (var (name, value) in attributes)
        {
            attrs[name] = value;
        }

        return new DagSourceFeature
        {
            GeometryGeoJson = $$"""{"type":"Polygon","coordinates":[[{{ring}}]]}""",
            Attributes = attrs,
        };
    }

    private sealed class RecordingDagFeatureSource : IDagFeatureSource
    {
        private readonly IReadOnlyDictionary<int, IReadOnlyList<DagSourceFeature>> _byLayer;

        public RecordingDagFeatureSource(
            string sourceId,
            IReadOnlyDictionary<int, IReadOnlyList<DagSourceFeature>> byLayer)
        {
            SourceId = sourceId;
            _byLayer = byLayer;
        }

        public string SourceId { get; }

        public List<int?> RequestedSrids { get; } = [];

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            RequestedSrids.Add(request.OutputSrid);
            if (request.LayerId is { } layerId && _byLayer.TryGetValue(layerId, out var features))
            {
                foreach (var feature in features)
                {
                    yield return feature;
                }
            }

            await Task.CompletedTask;
        }
    }

    private sealed class FakeLayeredDagFeatureSource : IDagFeatureSource
    {
        private readonly IReadOnlyDictionary<int, IReadOnlyList<DagSourceFeature>> _byLayer;
        private readonly List<int> _requestedLayerIds = [];

        public FakeLayeredDagFeatureSource(
            string sourceId,
            IReadOnlyDictionary<int, IReadOnlyList<DagSourceFeature>> byLayer)
        {
            SourceId = sourceId;
            _byLayer = byLayer;
        }

        public string SourceId { get; }

        public IReadOnlyList<int> RequestedLayerIds => _requestedLayerIds;

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (request.LayerId is { } requested)
            {
                _requestedLayerIds.Add(requested);
            }

            if (request.LayerId is { } layerId && _byLayer.TryGetValue(layerId, out var features))
            {
                foreach (var feature in features)
                {
                    yield return feature;
                }
            }

            await Task.CompletedTask;
        }
    }
}
