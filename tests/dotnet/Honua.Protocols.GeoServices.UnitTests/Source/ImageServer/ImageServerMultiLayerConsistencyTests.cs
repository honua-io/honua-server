// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Protocols.GeoServices.Soap;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerMultiLayerConsistencyTests
{
    private const string ServiceId = "multi-imagery";
    private const int FirstStorageLayerId = 10;
    private const int SecondStorageLayerId = 20;

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task MultiLayerService_FirstLayerEmptySecondPopulated_AllSoapAndRestOperationsSelectSameLayer()
    {
        var graph = BuildTwoLayerGraph();
        var rasterStore = Substitute.For<IRasterStore>();
        var secondRaster = ImageServerTestFixtures.CreateWorldRgbRasterInfo() with { LayerId = SecondStorageLayerId };
        rasterStore.GetPrimaryRasterInfoAsync(FirstStorageLayerId, Arg.Any<CancellationToken>())
            .Returns((RasterInfo?)null);
        rasterStore.GetPrimaryRasterInfoAsync(SecondStorageLayerId, Arg.Any<CancellationToken>())
            .Returns(secondRaster);
        rasterStore.ListRastersAsync(FirstStorageLayerId, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RasterInfo>());
        rasterStore.ListRastersAsync(SecondStorageLayerId, Arg.Any<CancellationToken>())
            .Returns([secondRaster]);

        var resolver = new MetadataV2ImageServerLayerResolver(new ResourceValidator(graph), graph, rasterStore);

        var restQuery = await resolver.ResolveFirstAccessibleLayerAsync(
            ServiceId, CreateContext(graph, rasterStore), AuthorizationOperation.Query, CancellationToken.None);
        var restExport = await resolver.ResolveFirstAccessibleLayerAsync(
            ServiceId, CreateContext(graph, rasterStore), AuthorizationOperation.Export, CancellationToken.None);
        restQuery.ErrorResult.Should().BeNull();
        restQuery.LayerId.Should().Be(FirstStorageLayerId);
        restExport.LayerId.Should().Be(FirstStorageLayerId);

        foreach (var soapOp in new[] { "GetServiceInfo", "GetFields", "GetView" })
        {
            var soapContext = CreateSoapContext(soapOp, graph, rasterStore);
            var soapResult = await ImageServerSoapEndpoints.HandlePostSoapImageServer(
                ServiceId, soapContext, resolver, rasterStore, exportHandler: null!, NullLogger<ImageServerSoapLog>.Instance);
            await soapResult.ExecuteAsync(soapContext);

            soapContext.Response.StatusCode.Should().Be(
                StatusCodes.Status404NotFound,
                "SOAP {0} must stay on layer {1} instead of jumping to layer {2}",
                soapOp,
                FirstStorageLayerId,
                SecondStorageLayerId);
        }
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task MultiLayerService_CallerCanQueryFirstButNotExport_ExportDeniesFirstInsteadOfSwitchingToSecond()
    {
        var restrictedPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["imagery-admin"] };
        var graph = BuildTwoLayerGraph(
            firstPolicy: restrictedPolicy,
            secondPolicy: new AccessPolicy { AllowAnonymous = true });
        var rasterStore = Substitute.For<IRasterStore>();
        var callerContext = new CallerAuth(CreateQueryOnlyFirstLayerPermissions(), CreateAnalystPrincipal());
        var resolver = new MetadataV2ImageServerLayerResolver(new ResourceValidator(graph), graph, rasterStore);

        var metadata = await resolver.ResolveFirstAccessibleLayerAsync(
            ServiceId, CreateContext(graph, rasterStore, callerContext), AuthorizationOperation.Metadata, CancellationToken.None);
        var query = await resolver.ResolveFirstAccessibleLayerAsync(
            ServiceId, CreateContext(graph, rasterStore, callerContext), AuthorizationOperation.Query, CancellationToken.None);
        var exportContext = CreateContext(graph, rasterStore, callerContext);
        var export = await resolver.ResolveFirstAccessibleLayerAsync(
            ServiceId, exportContext, AuthorizationOperation.Export, CancellationToken.None);

        metadata.ErrorResult.Should().BeNull();
        metadata.LayerId.Should().Be(FirstStorageLayerId);
        query.ErrorResult.Should().BeNull();
        query.LayerId.Should().Be(FirstStorageLayerId);
        export.LayerId.Should().Be(0);
        export.ErrorResult.Should().NotBeNull("Export must not silently switch to the secondary layer");
        await AssertGeoServicesErrorAsync(exportContext, export.ErrorResult!, StatusCodes.Status403Forbidden);
    }

    private static IPermissionResolver CreateQueryOnlyFirstLayerPermissions()
    {
        var resolver = Substitute.For<IPermissionResolver>();
        StubPermission(resolver,
            ("first-dataset", op => op == AuthorizationOperation.Metadata || op == AuthorizationOperation.Query),
            PermissionDecision.Allow(new PermissionGrant { Service = ServiceId, Layer = "first-dataset", Operation = "query" }));
        StubPermission(resolver,
            ("first-dataset", op => op == AuthorizationOperation.Export),
            PermissionDecision.NoMatch());
        StubPermission(resolver,
            ("second-dataset", _ => true),
            PermissionDecision.Allow(new PermissionGrant { Service = ServiceId, Layer = "second-dataset", Operation = "export" }));
        return resolver;
    }

    private static void StubPermission(
        IPermissionResolver resolver,
        (string LayerName, Expression<Predicate<AuthorizationOperation>> Operation) target,
        PermissionDecision decision)
    {
        resolver.AuthorizeAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), ServiceId, target.LayerName,
                Arg.Is(target.Operation), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(decision);
    }

    private static ClaimsPrincipal CreateAnalystPrincipal()
        => new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "analyst"), new Claim(ClaimTypes.Role, "imagery-viewer")],
            authenticationType: "test"));

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task MultiLayerService_UnorderedPublicationsAndMixedFeatureLayer_DeterministicallySelectsPrimaryRaster()
    {
        var graph = BuildMixedUnorderedGraph();
        var rasterStore = Substitute.For<IRasterStore>();
        var resolver = new MetadataV2ImageServerLayerResolver(new ResourceValidator(graph), graph, rasterStore);

        foreach (var operation in new[] { AuthorizationOperation.Metadata, AuthorizationOperation.Query, AuthorizationOperation.Export })
        {
            var resolution = await resolver.ResolveFirstAccessibleLayerAsync(
                ServiceId, CreateContext(graph, rasterStore), operation, CancellationToken.None);
            resolution.ErrorResult.Should().BeNull();
            resolution.LayerId.Should().Be(FirstStorageLayerId);
            resolution.PublicationId.Should().Be("pub-primary");
        }
    }

    [UnitTest]
    [Operation(Operations.GetServiceInfo)]
    public async Task MultiLayerService_ValidPopulatedFirstLayer_RestAndSoapOperationsUseFirstLayerConsistently()
    {
        var graph = BuildTwoLayerGraph();
        var firstRaster = ImageServerTestFixtures.CreateWorldRgbRasterInfo() with { Id = 101, LayerId = FirstStorageLayerId };
        var secondRaster = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) with { Id = 202, LayerId = SecondStorageLayerId };
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(FirstStorageLayerId, Arg.Any<CancellationToken>()).Returns([firstRaster]);
        rasterStore.ListRastersAsync(SecondStorageLayerId, Arg.Any<CancellationToken>()).Returns([secondRaster]);
        rasterStore.GetStatisticsAsync(
                FirstStorageLayerId, firstRaster.Id, Arg.Any<int[]?>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RasterStatistics>());
        rasterStore.GetHistogramsAsync(
                FirstStorageLayerId, firstRaster.Id, Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<RasterHistogram>());

        var resolver = new MetadataV2ImageServerLayerResolver(new ResourceValidator(graph), graph, rasterStore);
        var restResolution = await resolver.ResolveFirstAccessibleLayerAsync(
            ServiceId, CreateContext(graph, rasterStore), AuthorizationOperation.Query, CancellationToken.None);
        restResolution.ErrorResult.Should().BeNull();
        restResolution.LayerId.Should().Be(FirstStorageLayerId);

        var soapContext = CreateSoapContext("GetServiceInfo", graph, rasterStore);
        var soapResult = await ImageServerSoapEndpoints.HandlePostSoapImageServer(
            ServiceId, soapContext, resolver, rasterStore, exportHandler: null!, NullLogger<ImageServerSoapLog>.Instance);
        await soapResult.ExecuteAsync(soapContext);

        soapContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        soapContext.Response.Body.Position = 0;
        var doc = await XDocument.LoadAsync(soapContext.Response.Body, LoadOptions.None, CancellationToken.None);
        doc.Descendants().First(e => e.Name.LocalName == "Name").Value.Should().Be(ServiceId);

        var viewContext = CreateSoapContext("GetView", graph, rasterStore);
        var viewResult = await ImageServerSoapEndpoints.HandlePostSoapImageServer(
            ServiceId, viewContext, resolver, rasterStore, exportHandler: null!, NullLogger<ImageServerSoapLog>.Instance);
        await viewResult.ExecuteAsync(viewContext);
        viewContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        await rasterStore.DidNotReceive().ListRastersAsync(SecondStorageLayerId, Arg.Any<CancellationToken>());
        await rasterStore.Received().ListRastersAsync(FirstStorageLayerId, Arg.Any<CancellationToken>());
    }

    private static TestMetadataV2GraphProvider BuildTwoLayerGraph(
        AccessPolicy? firstPolicy = null,
        AccessPolicy? secondPolicy = null)
    {
        var openPolicy = new AccessPolicy { AllowAnonymous = true };
        var first = CreateLayerBundle(new LayerSpec
        {
            IdPrefix = "first",
            Name = "first-dataset",
            StorageLayerId = FirstStorageLayerId,
            LayerIndex = 0,
            Policy = firstPolicy ?? openPolicy,
        });
        var second = CreateLayerBundle(new LayerSpec
        {
            IdPrefix = "second",
            Name = "second-dataset",
            StorageLayerId = SecondStorageLayerId,
            LayerIndex = 1,
            Policy = secondPolicy ?? openPolicy,
        });
        var service = CreateImageService([ServiceProtocols.ImageServer], openPolicy);
        return new TestMetadataV2GraphProvider(new MetadataV2Graph
        {
            Services = [service],
            Resources = [first.Dataset, second.Dataset],
            StorageBindings = [first.Binding, second.Binding],
            Publications = [first.Layer, second.Layer],
        });
    }

    private static TestMetadataV2GraphProvider BuildMixedUnorderedGraph()
    {
        var openPolicy = new AccessPolicy { AllowAnonymous = true };
        var vector = CreateLayerBundle(new LayerSpec
        {
            IdPrefix = "vec",
            Name = "vectors",
            StorageLayerId = 5,
            LayerIndex = 0,
            DatasetType = MetadataV2ObjectType.FeatureDataset,
            LayerType = MetadataV2LayerType.OgcCollection,
            IsPrimary = true,
            Policy = openPolicy,
        });
        var secondary = CreateLayerBundle(new LayerSpec
        {
            IdPrefix = "secondary",
            Name = "secondary",
            StorageLayerId = SecondStorageLayerId,
            LayerIndex = 2,
            Policy = openPolicy,
        });
        var primary = CreateLayerBundle(new LayerSpec
        {
            IdPrefix = "primary",
            Name = "primary",
            StorageLayerId = FirstStorageLayerId,
            LayerIndex = 1,
            IsPrimary = true,
            Policy = openPolicy,
        });
        var service = CreateImageService([ServiceProtocols.ImageServer, ServiceProtocols.FeatureServer], openPolicy);
        return new TestMetadataV2GraphProvider(new MetadataV2Graph
        {
            Services = [service],
            Resources = [vector.Dataset, secondary.Dataset, primary.Dataset],
            StorageBindings = [vector.Binding, secondary.Binding, primary.Binding],
            Publications = [vector.Layer, secondary.Layer, primary.Layer],
        });
    }

    private static MetadataV2Service CreateImageService(string[] protocols, AccessPolicy policy) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "svc-multi", Name = ServiceId, Title = "Multi Imagery" },
        Protocols = protocols,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        AccessPolicy = policy,
    };

    private static (MetadataV2Object Dataset, MetadataV2StorageBinding Binding, MetadataV2Layer Layer) CreateLayerBundle(
        LayerSpec spec)
    {
        var dataset = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"ds-{spec.IdPrefix}", Name = spec.Name, Title = spec.Name },
            Type = spec.DatasetType,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = spec.Policy,
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"bind-{spec.IdPrefix}", Name = $"bind-{spec.IdPrefix}" },
            ObjectId = dataset.Metadata.Id,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = $"rasters.{spec.IdPrefix}",
            StorageLayerId = spec.StorageLayerId,
        };
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{spec.IdPrefix}", Name = spec.Name },
            ServiceId = "svc-multi",
            ObjectId = dataset.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = spec.LayerIndex,
            IsPrimary = spec.IsPrimary,
            LayerTypeValue = spec.LayerType,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        return (dataset, binding, layer);
    }

    private sealed class LayerSpec
    {
        public required string IdPrefix { get; init; }
        public required string Name { get; init; }
        public required int StorageLayerId { get; init; }
        public required int LayerIndex { get; init; }
        public required AccessPolicy Policy { get; init; }
        public MetadataV2ObjectType DatasetType { get; init; } = MetadataV2ObjectType.RasterDataset;
        public MetadataV2LayerType LayerType { get; init; } = MetadataV2LayerType.WmsLayer;
        public bool IsPrimary { get; init; }
    }

    private sealed record CallerAuth(IPermissionResolver PermissionResolver, ClaimsPrincipal User);

    private static DefaultHttpContext CreateContext(
        IMetadataV2GraphProvider graph,
        IRasterStore rasterStore,
        CallerAuth? caller = null)
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
        var multidimensional = Substitute.For<IImageServerMultidimensionalInfoBuilder>();
        multidimensional.BuildAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns((ImageServerMultidimensionalInfo?)null);
        var context = ImageServerTestFixtures.CreateContext($"/rest/services/{ServiceId}/ImageServer", services =>
        {
            services.AddLogging();
            services.AddOptions();
            services.AddValidationServices();
            services.AddSingleton(masks);
            services.AddSingleton(multidimensional);
            services.AddSingleton(graph);
            services.AddSingleton(rasterStore);
            services.AddSingleton(new ImageServerRasterMetadataHandler(
                graph, rasterStore, NullLogger<ImageServerRasterMetadataHandler>.Instance));
            if (caller is not null)
            {
                services.AddSingleton(caller.PermissionResolver);
            }
        });
        if (caller is not null)
        {
            context.User = caller.User;
        }

        return context;
    }

    private static DefaultHttpContext CreateSoapContext(
        string operationName,
        IMetadataV2GraphProvider graph,
        IRasterStore rasterStore)
    {
        var context = CreateContext(graph, rasterStore);
        context.Request.Path = $"/services/{ServiceId}/ImageServer";
        context.Request.ContentType = "text/xml";
        var soapXml = $"""
            <soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/">
              <soap:Body><{operationName} xmlns="{GeoServicesSoapNamespaces.Current}" /></soap:Body>
            </soap:Envelope>
            """;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(soapXml));
        return context;
    }
}
