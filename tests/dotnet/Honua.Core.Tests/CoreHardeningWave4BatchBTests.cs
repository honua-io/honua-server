// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests;

[Trait("Tier", "Fast")]
public sealed class CoreHardeningWave4BatchBTests
{
    private enum SampleMode
    {
        Alpha = 1,
        Beta = 2
    }

    [Fact]
    public void TilePredictor_RejectsOverflowingRowStride()
    {
        var pixels = new byte[16];
        var layout = new TilePixelLayout(
            TileWidth: int.MaxValue,
            SamplesPerPixel: 4,
            BitsPerSample: 8,
            Predictor: TilePixelLayout.PredictorHorizontalDifferencing,
            IsLittleEndian: true);

        var act = () => TilePredictor.Undo(pixels, in layout);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void CfCoordinateAxisIndexer_RejectsNonFiniteCoordinatesAndClampsWideFiniteInterval()
    {
        var nanAxis = new ZarrAxis("x", 3, [0, double.NaN, 2], 0, 2);
        CfCoordinateAxisIndexer.ResolveIndexRange(nanAxis, 0, 2).Succeeded.Should().BeFalse();

        var fineAxis = new ZarrAxis("t", 100_000_001, null, 0, 100);
        var wide = CfCoordinateAxisIndexer.ResolveIndexRange(fineAxis, -1e308, 1e308);
        wide.Succeeded.Should().BeTrue();
        wide.LowInclusive.Should().Be(0);
        wide.HighInclusive.Should().Be(100_000_000);

        var disjoint = CfCoordinateAxisIndexer.ResolveIndexRange(fineAxis, 1e307, 1e308);
        disjoint.Succeeded.Should().BeFalse();
    }

    [Fact]
    public void CogSampleReader_RequiresExactTypeAndBitDepthMatch()
    {
        var buffer = new byte[8];
        var extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 1, YMax = 1, Srid = 4326 };
        var float16 = new CogMetadata(1, 1, 1, "float16", 4326, "NONE", 1, 1, [], extent, BitsPerSample: 16);
        var int64 = new CogMetadata(1, 1, 1, "int64", 4326, "NONE", 1, 1, [], extent, BitsPerSample: 64);

        double.IsNaN(CogSampleReader.Read(buffer, 0, float16)).Should().BeTrue();
        double.IsNaN(CogSampleReader.Read(buffer, 0, int64)).Should().BeTrue();
        double.IsNaN(CogSampleReader.Read(buffer, int.MaxValue - 1, new CogMetadata(1, 1, 1, "uint32", 4326, "NONE", 1, 1, [], extent, BitsPerSample: 32))).Should().BeTrue();
    }

    [Fact]
    public void GeoServicesPerfParityGate_FailsNonFiniteRatios()
    {
        var verdict = GeoServicesPerfParityGate.Evaluate(
            sampleCount: 10,
            honuaToSourceP95Ratio: double.NaN,
            honuaToSourceP99Ratio: double.PositiveInfinity,
            budget: PerfParityBudget.GeoServicesDefault);

        verdict.Verdict.Should().Be(PerfParityVerdicts.Fail);
        verdict.Signals.Should().OnlyContain(s => s.Verdict == PerfParityVerdicts.Fail);
    }

    [Fact]
    public async Task OgcApiFeaturesMigrationScanner_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        var handler = new CancelingHandler(cts);
        using var http = new HttpClient(handler);
        var scanner = new OgcApiFeaturesMigrationScanner(
            http,
            NullLogger<OgcApiFeaturesMigrationScanner>.Instance,
            static (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var request = new OgcApiFeaturesScanRequest { ServiceUrl = "https://example.test/ogc" };

        var act = () => scanner.ScanSourceAsync(request, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("2026-01-01")]
    [InlineData("2026-01-01T12:34:56Z")]
    [InlineData("2026-01-01T12:34:56.123+02:00")]
    public void MetadataV2CustomFieldValidation_AcceptsStrictIsoDates(string value)
    {
        ValidateIsoDateField(value).Should().BeEmpty();
    }

    [Theory]
    [InlineData("01/02/2026")]
    [InlineData("14:30")]
    [InlineData("2026-01-01\r\n")]
    [InlineData(" 2026-01-01")]
    public void MetadataV2CustomFieldValidation_RejectsInvalidIsoDates(string value)
    {
        ValidateIsoDateField(value).Should().NotBeEmpty();
    }

    private static List<string> ValidateIsoDateField(string value)
    {
        var schema = new MetadataV2CustomFieldSchema
        {
            Name = "captured",
            Type = MetadataV2CustomFieldTypes.Date,
            AppliesTo = [MetadataV2CustomFieldKinds.Dataset]
        };
        var owner = new MetadataV2CustomFieldOwner(
            "ds",
            MetadataV2CustomFieldKinds.Dataset,
            new Dictionary<string, JsonElement> { ["captured"] = JsonSerializer.SerializeToElement(value) });
        var errors = new List<string>();
        MetadataV2CustomFieldValidation.ValidateItemCustomFields(errors, owner, [schema]);
        return errors;
    }

    [Theory]
    [InlineData(double.NaN, "P1D")]
    [InlineData(double.PositiveInfinity, "P1D")]
    [InlineData(10.0, "P1D\r\n")]
    public void MetadataV2DescriptiveValidation_RejectsInvalidResolutionOrDuration(
        double distanceMeters,
        string duration)
    {
        ValidateResolutionMetadata(distanceMeters, duration).Should().NotBeEmpty();
    }

    [Fact]
    public void MetadataV2DescriptiveValidation_AcceptsIsoWeekDuration()
    {
        ValidateResolutionMetadata(10.0, "P1W").Should().BeEmpty();
    }

    private static List<string> ValidateResolutionMetadata(double distanceMeters, string duration)
    {
        var metadata = new MetadataV2ObjectMetadata
        {
            SpatialResolution = new MetadataV2SpatialResolution { DistanceMeters = distanceMeters },
            TemporalResolution = duration
        };
        var errors = new List<string>();
        MetadataV2DescriptiveValidation.Validate(errors, "ds", metadata);
        return errors;
    }

    [Theory]
    [InlineData(null, "https://www.opengis.net/def/crs/OGC/1.3/CRS84", 4326)]
    [InlineData(null, "https://www.opengis.net/def/crs/OGC/1.3/CRS84h", 4326)]
    [InlineData(0, "EPSG:3857", 3857)]
    [InlineData(null, "EPSG:-4326", null)]
    [InlineData(null, "http://example.com:8080/", null)]
    [InlineData(null, "IAU:2015:30100", null)]
    public void MetadataV2SpatialReference_ResolveSridHandlesAuthoritiesStrictly(int? srid, string crs, int? expected)
    {
        var reference = new MetadataV2SpatialReference { Srid = srid, Crs = crs };

        reference.ResolveSrid().Should().Be(expected);
    }

    [Theory]
    [InlineData("flase")]
    [InlineData("disable")]
    [InlineData("n")]
    public void ConfigurationFeatureExtensions_RejectsUnrecognizedTokens(string raw)
    {
        BuildFlagConfig(raw).IsFeatureEnabled("FLAG").Should().BeFalse();
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("on")]
    public void ConfigurationFeatureExtensions_AcceptsAllowlistedTokens(string raw)
    {
        BuildFlagConfig(raw).IsFeatureEnabled("FLAG").Should().BeTrue();
    }

    private static IConfiguration BuildFlagConfig(string raw)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["HONUA_FLAG"] = raw })
            .Build();

    [Fact]
    public void ConfigurationValueExtensions_RejectsNonFiniteFloatsAndUndefinedEnums()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ratio"] = "NaN",
                ["singleRatio"] = "Infinity",
                ["mode"] = "99999"
            })
            .Build();

        var doubleAct = () => config.GetValueOrDefault("ratio", 1.0);
        var singleAct = () => config.GetValueOrDefault("singleRatio", 1.0f);
        var enumAct = () => config.GetValueOrDefault("mode", SampleMode.Alpha);

        doubleAct.Should().Throw<InvalidOperationException>();
        singleAct.Should().Throw<InvalidOperationException>();
        enumAct.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void TenantOwnership_DeniesNullRequestTenantWhenDefaultIsUnset()
    {
        var options = new TenantIsolationOptions { Enabled = true, DefaultTenantId = null };

        TenantOwnership.CanAccess(null, null, options).Should().BeFalse();
        var scope = TenantOwnership.CreateScopeFilter(null, null, options);
        scope.Should().NotBeNull();
        scope!.IncludeUnassigned.Should().BeFalse();
    }

    [Theory]
    [InlineData("EPSG:-1")]
    [InlineData("EPSG:0")]
    [InlineData("EPSG:+4326")]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/-4326")]
    public void CrsParsers_RejectNonPositiveOrSignedSrids(string crs)
    {
        ExtentExtensions.TryExtractSridFromCrs(crs, out _).Should().BeFalse();
        SpatialReferenceExtensions.FromOgcCrsUri(crs).Should().BeNull();
    }

    [Fact]
    public async Task FeatureEditGuard_ThrowsOnUnknownConcurrencyPolicy()
    {
        var locks = Substitute.For<IFeatureLockService>();
        var guard = new FeatureEditGuard(locks);
        var intent = new FeatureEditIntent(new FeatureRef("svc", 0, "1"), "update");

        var act = async () => await guard.EvaluateAsync(intent, (FeatureEditConcurrencyPolicy)999);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void RasterWarpResampler_RejectsShortValidityMaskAndOverflowingDimensions()
    {
        var plane = new SourceRasterPlane
        {
            Width = 2,
            Height = 2,
            Samples = [1, 2, 3, 4],
            ValidityMask = [1]
        };
        var grid = new SampleCoordinateGrid
        {
            OutputWidth = 1,
            OutputHeight = 1,
            SourceX = [0],
            SourceY = [0]
        };

        var maskAct = () => RasterWarpResampler.ResamplePlane(plane, grid, RasterResampling.Nearest);
        maskAct.Should().Throw<ArgumentException>();

        var bigGrid = new SampleCoordinateGrid
        {
            OutputWidth = int.MaxValue,
            OutputHeight = 2,
            SourceX = [],
            SourceY = []
        };
        var overflowAct = () => RasterWarpResampler.ResamplePlane(plane with { ValidityMask = null }, bigGrid, RasterResampling.Nearest);
        overflowAct.Should().Throw<OverflowException>();
    }

    [Fact]
    public void ReleaseImageDigest_AcceptsPinnedEcsTaskDefinitionArn()
    {
        ReleaseImageDigest.IsEcsTaskDefinitionArn("arn:aws:ecs:us-east-1:123456789012:task-definition/honua:42")
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("arn:aws:ecs:us-east-1:123456789012:task-definition/honua")]
    [InlineData("arn:foo:task-definition/bar")]
    public void ReleaseImageDigest_RejectsUnpinnedOrInvalidEcsTaskDefinitionArn(string arn)
    {
        ReleaseImageDigest.IsEcsTaskDefinitionArn(arn).Should().BeFalse();
    }

    [Fact]
    public void GeoprocessingOutputObjectKeys_RejectsTraversalAndCultureDigits()
    {
        var act = () => GeoprocessingOutputObjectKeys.Build("gp/out", "../job", 1, "out", "file.tif");
        act.Should().Throw<ArgumentException>();

        GeoprocessingOutputObjectKeys.TryParse("gp/out", "gp/out/job/a+1/out/file.tif", out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("Authorization: SharedKey acct:secret")]
    [InlineData("Authorization: SharedKeyLite acct:secret")]
    [InlineData("Authorization: Digest username=alice")]
    [InlineData("Authorization: AWS4-HMAC-SHA256 Credential=abc/def")]
    public void WorkspacePathSanitizer_RedactsExtendedAuthorizationSchemes(string text)
    {
        var sanitized = WorkspacePathSanitizer.SanitizeForClient(text, null);

        sanitized.Should().NotContain("acct:secret");
        sanitized.Should().NotContain("username=alice");
        sanitized.Should().NotContain("Credential=abc");
    }

    [Fact]
    public void WorkTaskStateMachine_RefusesUnknownActionForPlanners()
    {
        var task = new WorkTask
        {
            TaskId = Guid.NewGuid(),
            ServiceId = "svc",
            Type = WorkTaskType.Inspection,
            Status = WorkTaskStatus.Assigned,
            Version = 1,
            GeometrySource = "asset",
            Title = "Inspect",
            Form = new WorkTaskFormReference { FormId = "f", Version = 1 },
            CreatedBy = "planner"
        };
        var planner = new WorkTaskActor("planner") { IsPlanner = true };

        var decision = WorkTaskStateMachine.CheckPrecondition(task, "unknown_action", planner);

        decision.Should().NotBeNull();
        decision!.Allowed.Should().BeFalse();
    }

    [Fact]
    public void TileMath_GetTileBoundsGeographicHandlesHighZoomAndRejectsNegative()
    {
        var negAct = () => TileMath.GetTileBoundsGeographic(0, 0, -1);
        negAct.Should().Throw<ArgumentOutOfRangeException>();

        var bounds = TileMath.GetTileBoundsGeographic(0, 0, 30);
        double.IsFinite(bounds.XMin).Should().BeTrue();
        double.IsFinite(bounds.XMax).Should().BeTrue();
        bounds.XMax.Should().BeGreaterThan(bounds.XMin);
    }

    private sealed class CancelingHandler(CancellationTokenSource cts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/conformance", StringComparison.Ordinal) == true)
            {
                cts.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(cts.Token);
            }

            var json = request.RequestUri?.AbsolutePath.EndsWith("/collections", StringComparison.Ordinal) == true
                ? """{"collections":[]}"""
                : """{"title":"test","links":[{"rel":"conformance","href":"https://example.test/ogc/conformance"},{"rel":"data","href":"https://example.test/ogc/collections"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
