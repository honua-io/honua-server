// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.MapServer;
using Honua.Protocols.GeoServices.VectorTileServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

/// <summary>
/// Regression tests for GeoServices FeatureServer, MapServer, and VectorTileServer audit fixes
/// (GEO-02, GEO-07, GEO-09, GEO-10, GEO-11, GEO-12, GADV-05).
/// </summary>
public sealed class AuditFixGeoServicesBatch1Tests
{
    private static MetadataV2Object CreateLayerWithHiddenField(string hiddenFieldName = "secret_notes")
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, Editable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
                new MetadataV2Field { Name = hiddenFieldName, Type = MetadataV2FieldType.String, Nullable = true, Editable = true, Hidden = true }
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326 }
            }
        };

    private static (MetadataV2Service Service, MetadataV2Layer Publication, TestMetadataV2GraphProvider GraphProvider) BuildSingleLayerGraph(
        MetadataV2Object resource,
        string serviceName,
        string protocol,
        AccessPolicy? serviceAccessPolicy = null)
    {
        var effectivePolicy = serviceAccessPolicy ?? new AccessPolicy { AllowAnonymous = true };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = serviceName },
            Protocols = [protocol],
            PublicationIds = ["pub-1"],
            AccessPolicy = effectivePolicy
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = "svc-1",
            ResourceId = resource.Metadata.Id,
            LayerIndex = 0,
            StorageBindingId = "bind-1"
        };
        var graph = new MetadataV2Graph
        {
            Resources = [resource],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "bind-1", Name = "bind-1" },
                    ResourceId = resource.Metadata.Id,
                    StorageLayerId = 1
                }
            ],
            Services = [service],
            Publications = [publication]
        };
        return (service, publication, new TestMetadataV2GraphProvider(graph));
    }

    [UnitTest]
    public void BuildTopFeaturesJsonResponse_OmitsHiddenSchemaFieldsFromAttributes_GEO07()
    {
        var resource = CreateLayerWithHiddenField("ssn");
        var feature = Feature.Create(
            1,
            geometry: null,
            ImmutableDictionary.CreateRange(new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Alice",
                ["ssn"] = "123-45-6789"
            }));

        var result = QueryResult<Feature>.Create(1, [feature], hasMoreResults: false);

        var wildcardResponse = FeatureServerEndpoints.BuildTopFeaturesJsonResponse(
            result, resource, returnGeometry: false, outputSrid: 4326, outFields: ["*"]);
        wildcardResponse.Features.Should().ContainSingle();
        wildcardResponse.Features![0].Attributes.Should().NotContainKey("ssn");
        wildcardResponse.Features[0].Attributes.Should().ContainKey("name");

        var explicitHiddenResponse = FeatureServerEndpoints.BuildTopFeaturesJsonResponse(
            result, resource, returnGeometry: false, outputSrid: 4326, outFields: ["name", "ssn"]);
        explicitHiddenResponse.Features.Should().ContainSingle();
        explicitHiddenResponse.Features![0].Attributes.Should().NotContainKey("ssn");
        explicitHiddenResponse.Features[0].Attributes.Should().ContainKey("name");
    }

    [UnitTest]
    public void ConvertFeatureToGeoServices_OmitsPublisherHiddenSchemaFields_GEO10()
    {
        var resource = CreateLayerWithHiddenField("secret_notes");
        var feature = Feature.Create(
            1,
            geometry: null,
            ImmutableDictionary.CreateRange(new Dictionary<string, object?>
            {
                ["objectid"] = 1L,
                ["name"] = "Lot A",
                ["secret_notes"] = "confidential-internal-only"
            }));

        var method = typeof(FeatureServerEndpoints).GetMethod(
            "ConvertFeatureToGeoServices",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var converted = (GeoServicesFeature)method!.Invoke(null, [feature, resource, null])!;
        converted.Attributes.Should().NotContainKey("secret_notes");
        converted.Attributes.Should().ContainKey("name");
    }

    [UnitTest]
    public async Task AppendUpsertMatchingField_RejectsHiddenAndMaskedFields_GEO12()
    {
        var resource = CreateLayerWithHiddenField("secret_code");

        FeatureServerEndpoints.IsAppendMatchField(resource, "name").Should().BeTrue();
        FeatureServerEndpoints.IsAppendMatchField(resource, "secret_code").Should().BeFalse();

        var featureReader = Substitute.For<IFeatureReader>();
        var filterService = Substitute.For<IFilterExpressionService>();
        var features = new[]
        {
            new GeoServicesFeature
            {
                Attributes = new Dictionary<string, object?> { ["secret_code"] = "X1" }
            }
        };

        var (matches, error) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            featureReader,
            filterService,
            resource,
            storageLayerId: 1,
            features,
            matchingField: "secret_code",
            CancellationToken.None);

        matches.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
        await featureReader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);

        // MaskedFieldReferenceException from featureReader also maps cleanly to a validation error
        filterService.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call => FilterTranslationResult.Success(call.Arg<FilterExpression>(), new SqlFragment("name = @p0", ["A"])));
        featureReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns<QueryResult<Feature>>(_ => throw new MaskedFieldReferenceException("name", "filter"));

        var maskedFeatures = new[]
        {
            new GeoServicesFeature
            {
                Attributes = new Dictionary<string, object?> { ["name"] = "A" }
            }
        };
        var (maskedMatches, maskedError) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            featureReader,
            filterService,
            resource,
            storageLayerId: 1,
            maskedFeatures,
            matchingField: "name",
            CancellationToken.None);

        maskedMatches.Should().BeNull();
        maskedError.Should().Contain("does not exist");
    }

    [UnitTest]
    public async Task DeleteFeatures_WhereFilterWithGdbVersion_QueriesTargetVersionAndRejectsUnknownVersion_GEO02()
    {
        var resource = CreateLayerWithHiddenField();
        var (service, publication, graphProvider) = BuildSingleLayerGraph(
            resource, "test-svc", ServiceProtocols.FeatureServer);

        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceLayerV2Async("test-svc", 0, ServiceProtocols.FeatureServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(new MetadataV2ServiceLayerTriple(service, publication, resource)));

        var licenseService = Substitute.For<ILicenseEntitlementService>();
        licenseService.CheckEntitlement(Arg.Any<string>())
            .Returns(call => new LicenseEntitlementDecision(
                call.Arg<string>(),
                IsActive: true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                RequiredEdition: null,
                UpgradeMessage: string.Empty));

        var branchId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var branchVersion = new GdbVersion
        {
            VersionId = branchId,
            VersionName = "alice.edit_branch",
            Owner = "alice",
            Access = VersionAccess.Public,
            State = VersionState.Active,
            CommonAncestorGeneration = 1,
            BranchGeneration = 1,
            CreatedAt = now,
            ModifiedAt = now
        };
        var versionContext = VersionContext.ForVersion(branchVersion);

        var versionManager = Substitute.For<IVersionManager>();
        versionManager.SupportsVersioning.Returns(true);
        versionManager.ResolveAsync("alice.edit_branch", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(versionContext);
        versionManager.ResolveAsync("nonexistent.branch", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns((VersionContext?)null);
        versionManager.ListAsync(Arg.Any<CancellationToken>())
            .Returns([branchVersion]);

        var capturedQueries = new List<FeatureQuery>();
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryAsync(1, Arg.Do<FeatureQuery>(q => capturedQueries.Add(q)), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, [], hasMoreResults: false));

        var filterService = Substitute.For<IFilterExpressionService>();
        filterService.Parse(FilterLanguage.GeoServicesSql, Arg.Any<string>())
            .Returns(FilterParseResult.Success(new BinaryExpression(
                new PropertyReference("name"), BinaryOperator.Equal, new Literal("x", LiteralType.Text))));
        filterService.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call => FilterTranslationResult.Success(call.Arg<FilterExpression>(), new SqlFragment("name = @p0", ["x"])));

        var queryValidator = Substitute.For<ICommonQueryValidator>();
        queryValidator.ValidateAllowedParameters(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<IReadOnlySet<string>>())
            .Returns(ValidationResult.Success());

        var method = typeof(FeatureServerEndpoints).GetMethod(
            "HandleDeleteFeatures",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        DefaultHttpContext BuildDeleteContext(string gdbVersion)
        {
            var services = new ServiceCollection();
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
            services.AddSingleton(resourceValidator);
            services.AddSingleton(licenseService);
            services.AddSingleton(versionManager);
            services.AddSingleton(featureReader);
            services.AddSingleton(filterService);
            services.AddSingleton(queryValidator);
            services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
            services.AddSingleton<IRouteParameterValidator>(new RouteParameterValidator());
            services.AddSingleton(Options.Create(new RbacOptions()));
            services.AddSingleton(Options.Create(new LimitsOptions()));
            var ctx = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/rest/services/test-svc/FeatureServer/0/deleteFeatures";
            ctx.Request.QueryString = new QueryString($"?where=name%3D%27x%27&gdbVersion={Uri.EscapeDataString(gdbVersion)}&f=json");
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "alice"), new Claim(ClaimTypes.Role, "admin")],
                "test"));
            ctx.Response.Body = new MemoryStream();
            return ctx;
        }

        // Case 1: valid branch version -> filter query must execute with VersionContext set to branch
        var ctx1 = BuildDeleteContext("alice.edit_branch");
        var res1 = await (Task<IResult>)method!.Invoke(null, ["test-svc", 0, ctx1, Options.Create(new LimitsOptions())])!;
        await res1.ExecuteAsync(ctx1);
        capturedQueries.Should().ContainSingle();
        capturedQueries[0].VersionContext.Should().NotBeNull();
        capturedQueries[0].VersionContext!.Value.VersionId.Should().Be(branchId);

        // Case 2: unknown gdbVersion -> must return 404 even when DEFAULT has 0 matching rows
        var ctx2 = BuildDeleteContext("nonexistent.branch");
        var res2 = await (Task<IResult>)method.Invoke(null, ["test-svc", 0, ctx2, Options.Create(new LimitsOptions())])!;
        await res2.ExecuteAsync(ctx2);
        ctx2.Response.Body.Position = 0;
        using var doc2 = await JsonDocument.ParseAsync(ctx2.Response.Body);
        var statusOrCode = ctx2.Response.StatusCode == 404
            || (doc2.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == 404);
        statusOrCode.Should().BeTrue("unknown gdbVersion must fail with 404 even with 0 matches");
    }

    [UnitTest]
    public async Task QueryH3_OutStatisticsOnHiddenOrMaskedField_Returns400WithoutQueryingStore_GEO09()
    {
        var resource = CreateLayerWithHiddenField("secret_score");
        var (service, publication, graphProvider) = BuildSingleLayerGraph(
            resource, "test-svc", ServiceProtocols.FeatureServer);

        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceLayerV2Async("test-svc", 0, ServiceProtocols.FeatureServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(new MetadataV2ServiceLayerTriple(service, publication, resource)));

        var licenseService = Substitute.For<ILicenseEntitlementService>();
        licenseService.CheckEntitlement(Arg.Any<string>())
            .Returns(call => new LicenseEntitlementDecision(
                call.Arg<string>(),
                IsActive: true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                RequiredEdition: null,
                UpgradeMessage: string.Empty));

        var featureReader = Substitute.For<IFeatureReader>();
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("name"));

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton(resourceValidator);
        services.AddSingleton(licenseService);
        services.AddSingleton(featureReader);
        services.AddSingleton(maskSource);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton<IRouteParameterValidator>(new RouteParameterValidator());
        services.AddSingleton(Options.Create(new LimitsOptions()));

        var method = typeof(FeatureServerEndpoints).GetMethod(
            "HandleQueryH3Core",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        foreach (var field in new[] { "secret_score", "name" })
        {
            var ctx = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            ctx.Request.Path = "/rest/services/test-svc/FeatureServer/0/queryH3";
            ctx.Response.Body = new MemoryStream();

            var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
            {
                ["resolution"] = "5",
                ["outStatistics"] = $"[{{\"statisticType\":\"max\",\"onStatisticField\":\"{field}\",\"outStatisticFieldName\":\"m\"}}]"
            };

            var result = await (Task<IResult>)method!.Invoke(null, ["test-svc", 0, values, ctx])!;
            await result.ExecuteAsync(ctx);
            ctx.Response.Body.Position = 0;
            var body = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
            using var doc = JsonDocument.Parse(body);
            var is400 = ctx.Response.StatusCode == 400
                || (doc.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == 400);
            is400.Should().BeTrue($"outStatistics on withheld field '{field}' must return 400, got status={ctx.Response.StatusCode}, body={body}");
        }

        await featureReader.DidNotReceiveWithAnyArgs()
            .QueryH3Async(default, default!, default!, default);
    }

    [UnitTest]
    public async Task MapServerExport_DynamicLayersDrawingInfoOnHiddenField_RejectsWith400WithoutQueryingStore_GEO11()
    {
        var resource = CreateLayerWithHiddenField("secret_tier");
        var (service, _, graphProvider) = BuildSingleLayerGraph(
            resource, "test-svc", ServiceProtocols.MapServer);

        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async("test-svc", ServiceProtocols.MapServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service));

        var featureReader = Substitute.For<IFeatureReader>();
        var styleCatalog = Substitute.For<ILayerStyleCatalog>();
        var styleConverter = Substitute.For<IGeoServicesStyleConverter>();
        var filterService = Substitute.For<IFilterExpressionService>();
        var queryValidator = new CommonQueryValidator(Options.Create(new LimitsOptions()));

        var loggedErrors = new List<string>();
        using var loggerFactory = new CapturingLoggerFactory(loggedErrors);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(loggerFactory);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton(resourceValidator);
        services.AddSingleton(featureReader);
        services.AddSingleton(styleCatalog);
        services.AddSingleton(styleConverter);
        services.AddSingleton(filterService);
        services.AddSingleton<ICommonQueryValidator>(queryValidator);
        services.AddSingleton(Options.Create(new MapServerDynamicLayersOptions()));
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton<IRouteParameterValidator>(new RouteParameterValidator());
        services.AddSingleton(Options.Create(new LimitsOptions()));

        var dynamicLayersJson = """[{"id":0,"source":{"type":"mapLayer","mapLayerId":0},"drawingInfo":{"renderer":{"type":"uniqueValue","field1":"secret_tier","uniqueValueInfos":[]}}}]""";

        var ctx = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/rest/services/test-svc/MapServer/export";
        ctx.Request.RouteValues["serviceId"] = "test-svc";
        ctx.Request.QueryString = new QueryString(
            $"?bbox=-10,-10,10,10&bboxSR=4326&imageSR=4326&size=64,64&f=json&dynamicLayers={Uri.EscapeDataString(dynamicLayersJson)}");
        ctx.Response.Body = new MemoryStream();

        var method = typeof(MapServerEndpoints).GetMethod(
            "HandleExport",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var result = await (Task<IResult>)method!.Invoke(null, [ctx])!;
        await result.ExecuteAsync(ctx);

        ctx.Response.Body.Position = 0;
        var exportBody = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
        using var doc = JsonDocument.Parse(exportBody);
        var is400 = ctx.Response.StatusCode == 400
            || (doc.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == 400);
        is400.Should().BeTrue($"dynamicLayers drawingInfo referencing Hidden=true field must be rejected with 400, got status={ctx.Response.StatusCode}, body={exportBody}, errors={string.Join(" | ", loggedErrors)}");
        await featureReader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    public async Task VectorTileServer_TileMapSpritesAndGlyphs_EnforceServiceAccessPolicy_GADV05()
    {
        var restrictedService = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-vt", Name = "private-vt" },
            Protocols = [ServiceProtocols.VectorTileServer],
            AccessPolicy = new AccessPolicy
            {
                AllowAnonymous = false,
                AllowedRoles = ["analyst"]
            }
        };

        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async("private-vt", ServiceProtocols.VectorTileServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(restrictedService));

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(resourceValidator);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton<IRouteParameterValidator>(new RouteParameterValidator());
        services.AddSingleton(Options.Create(new LimitsOptions()));
        var sp = services.BuildServiceProvider();

        DefaultHttpContext CreateAnonContext(string path)
        {
            var ctx = new DefaultHttpContext { RequestServices = sp };
            ctx.Request.Path = path;
            ctx.Request.RouteValues["serviceId"] = "private-vt";
            ctx.Response.Body = new MemoryStream();
            return ctx;
        }

        // 1. tilemap
        var tileMapMethod = typeof(VectorTileServerEndpoints).GetMethod(
            "HandleTileMapAsync",
            BindingFlags.Static | BindingFlags.NonPublic);
        tileMapMethod.Should().NotBeNull();
        var tmCtx = CreateAnonContext("/rest/services/private-vt/VectorTileServer/tilemap/0/0/0/1/1");
        var tmResult = await (Task<IResult>)tileMapMethod!.Invoke(null, [tmCtx, 0, 0, 0, 1, 1])!;
        await tmResult.ExecuteAsync(tmCtx);
        tmCtx.Response.Body.Position = 0;
        var tmBody = Encoding.UTF8.GetString(((MemoryStream)tmCtx.Response.Body).ToArray());
        using (var tmDoc = JsonDocument.Parse(tmBody))
        {
            tmDoc.RootElement.TryGetProperty("error", out var tmErr).Should().BeTrue($"tilemap must reject anonymous caller on restricted service, got: {tmBody}");
            tmErr.GetProperty("code").GetInt32().Should().BeOneOf(401, 403, 499);
        }

        // 2. sprite
        var spriteMethod = typeof(VectorTileServerEndpoints).GetMethod(
            "HandleGetSpriteResource",
            BindingFlags.Static | BindingFlags.NonPublic);
        spriteMethod.Should().NotBeNull();
        var spCtx = CreateAnonContext("/rest/services/private-vt/VectorTileServer/resources/sprites/sprite.json");
        var spResult = await (Task<IResult>)spriteMethod!.Invoke(null, [spCtx, "sprite.json"])!;
        await spResult.ExecuteAsync(spCtx);
        spCtx.Response.Body.Position = 0;
        var spBody = Encoding.UTF8.GetString(((MemoryStream)spCtx.Response.Body).ToArray());
        using (var spDoc = JsonDocument.Parse(spBody))
        {
            spDoc.RootElement.TryGetProperty("error", out var spErr).Should().BeTrue($"sprite must reject anonymous caller on restricted service, got: {spBody}");
            spErr.GetProperty("code").GetInt32().Should().BeOneOf(401, 403, 499);
        }

        // 3. glyph
        var glyphMethod = typeof(VectorTileServerEndpoints).GetMethod(
            "HandleGetGlyphRange",
            BindingFlags.Static | BindingFlags.NonPublic);
        glyphMethod.Should().NotBeNull();
        var glCtx = CreateAnonContext("/rest/services/private-vt/VectorTileServer/resources/fonts/Noto%20Sans%20Regular/0-255.pbf");
        var glResult = await (Task<IResult>)glyphMethod!.Invoke(null, [glCtx, "Noto Sans Regular", "0-255"])!;
        await glResult.ExecuteAsync(glCtx);
        glCtx.Response.Body.Position = 0;
        var glBody = Encoding.UTF8.GetString(((MemoryStream)glCtx.Response.Body).ToArray());
        using (var glDoc = JsonDocument.Parse(glBody))
        {
            glDoc.RootElement.TryGetProperty("error", out var glErr).Should().BeTrue($"glyph must reject anonymous caller on restricted service, got: {glBody}");
            glErr.GetProperty("code").GetInt32().Should().BeOneOf(401, 403, 499);
        }
    }

    private sealed class CapturingLoggerFactory(List<string> errors) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(errors);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(List<string> errors) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                errors.Add(exception.ToString());
            }
        }
    }
}
