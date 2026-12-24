// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpRenderAndPublishSecurityTests
{
    private const string ServiceId = "svc-parcels";
    private const string ResourceId = "res-parcels";
    private const int StorageLayerId = 42;

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RenderMap_AppliedStyleReferencingMaskedField_StripsWithheldLayerBeforeRender()
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_status"));
        var styleCatalog = Substitute.For<IStyleCatalog>();
        styleCatalog.GetStylesForLayerAsync(StorageLayerId, Arg.Any<CancellationToken>())
            .Returns([SecretFilteredStyle()]);
        MapRenderRequest? captured = null;
        var renderer = CapturingRenderer(req => captured = req);
        using var services = BuildRenderServices(new RenderServiceSpec
        {
            MaskSource = maskSource,
            StyleCatalog = styleCatalog,
            Renderer = renderer
        });

        var response = await DispatchRenderAsync(services, "[-10,-10,10,10]");

        response.Error.Should().BeNull();
        captured.Should().NotBeNull();
        captured!.Value.AppliedStyleJsonByLayerId.Should().ContainKey(StorageLayerId);
        captured.Value.AppliedStyleJsonByLayerId![StorageLayerId].Should().NotContain("secret_status");
        captured.Value.AppliedStyleJsonByLayerId[StorageLayerId].Should().NotContain("secret-layer");
    }

    [UnitTheory]
    [InlineData("Parcels Dataset")]
    [InlineData("Dataset On The Same Storage Layer")]
    [Operation(Operations.StudioLifecycle)]
    public async Task PublishResultMaterializer_InputLayerWithRlsPolicy_RefusesPublication(string policyLayer)
    {
        var rlsStore = Substitute.For<IRlsPolicyStore>();
        rlsStore.ListPoliciesAsync(Arg.Any<CancellationToken>())
            .Returns(
            [
                new RlsPolicy
                {
                    PolicyId = Guid.NewGuid(),
                    Role = "analyst",
                    Service = ServiceId,
                    Layer = policyLayer,
                    Attribute = "owner_id",
                    ClaimType = "sub"
                }
            ]);
        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<MetadataV2Layer>(),
                Arg.Any<MetadataV2Object>(),
                Arg.Any<MetadataV2Service?>(),
                AuthorizationOperation.Query,
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        using var services = BuildPublishServices(rlsStore, authorizer);
        var context = AuthenticatedContext(services);

        var act = () => PublishResultMaterializer.EnsureAudienceNotWidenedAsync(
            context,
            JobReadingLayer(StorageLayerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*row*field*");
    }

    private static StyleCatalogRecord SecretFilteredStyle() => new()
    {
        StyleId = "style-secret",
        Title = "Secret Style",
        StyleVersion = 1,
        MapLibreStyleJson = """
            {"version":8,"sources":{},"layers":[{"id":"secret-layer","type":"fill","filter":["==","secret_status","vip"],"paint":{"fill-color":"#ff0000"}}]}
            """
    };

    private static IRasterMapRenderer CapturingRenderer(Action<MapRenderRequest> capture)
    {
        var renderer = Substitute.For<IRasterMapRenderer>();
        renderer.RenderDatasetMapAsync(Arg.Any<int[]>(), Arg.Do(capture), Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = [1, 2, 3, 4], ContentType = "image/png", Width = 64, Height = 64 });
        return renderer;
    }

    private static ServiceProvider BuildRenderServices(RenderServiceSpec spec)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider());
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddOptions<RbacOptions>();
        services.AddSingleton(Substitute.For<IFeatureReader>());
        services.AddSingleton(spec.Renderer);
        var tempFiles = Substitute.For<ITemporaryFileService>();
        tempFiles.StoreTemporaryFileAsync(
                Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<TimeSpan?>(),
                Arg.Any<ClaimsPrincipal?>(), Arg.Any<CancellationToken>())
            .Returns("honua://artifacts/map.png");
        services.AddSingleton(tempFiles);
        if (spec.MaskSource is not null)
        {
            services.AddSingleton(spec.MaskSource);
        }
        if (spec.StyleCatalog is not null)
        {
            services.AddSingleton(spec.StyleCatalog);
        }
        return services.BuildServiceProvider();
    }

    private static async Task<McpJsonRpcResponse> DispatchRenderAsync(IServiceProvider services, string bboxJson)
    {
        var surface = new McpDataAccessSurface(
            [new RenderMapTool(NullLogger<RenderMapTool>.Instance)],
            [],
            NullLogger<McpDataAccessSurface>.Instance);
        using var idDoc = JsonDocument.Parse("\"render-1\"");
        using var paramsDoc = JsonDocument.Parse(
            "{\"name\":\"" + RenderMapTool.ToolName + "\",\"arguments\":{\"layers\":[{\"serviceId\":\""
            + ServiceId + "\",\"serviceLayerIndex\":0}],\"bbox\":" + bboxJson + "}}");
        var request = new McpJsonRpcRequest
        {
            JsonRpc = "2.0",
            Id = idDoc.RootElement.Clone(),
            Method = "tools/call",
            Params = paramsDoc.RootElement.Clone()
        };
        return (await surface.DispatchAsync(AuthenticatedContext(services), request, CancellationToken.None))!;
    }

    private static ServiceProvider BuildPublishServices(IRlsPolicyStore rlsStore, ILayerAccessAuthorizer authorizer)
    {
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.GetProcess("buffer").Returns(new ProcessDefinition
        {
            ProcessId = "buffer",
            Title = "Buffer",
            Description = "Buffer geometries.",
            Category = "geometry",
            ExecutionKind = ProcessExecutionKind.Job,
            OutputArtifactKinds = [ArtifactKind.FeatureLayer],
            Parameters =
            [
                new ProcessParameterSpec
                {
                    Name = "inputLayer",
                    DisplayName = "Input Layer",
                    Description = "Input layer id.",
                    ValueType = ProcessParameterValueType.LayerId,
                    Required = true,
                    IsAuthorizationSelector = true
                }
            ]
        });
        var services = new ServiceCollection();
        services.AddSingleton(catalog);
        services.AddSingleton(authorizer);
        services.AddSingleton<IMetadataV2GraphProvider>(BuildGraphProvider());
        services.AddSingleton(rlsStore);
        return services.BuildServiceProvider();
    }

    private static ExecutionJobRecord JobReadingLayer(int layerId) => new()
    {
        OperationId = "job-1",
        Status = ExecutionJobStatus.Succeeded,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.KubernetesJob,
            Backend = "test",
            Kind = ExecutionJobKind.Geoprocessing,
            WorkloadName = "gp-buffer",
            Parameters = new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "buffer",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.inputLayer"] = layerId.ToString(CultureInfo.InvariantCulture)
            }
        }
    };

    private static DefaultHttpContext AuthenticatedContext(IServiceProvider services)
    {
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.RequestServices = services;
        return context;
    }

    private static TestMetadataV2GraphProvider BuildGraphProvider()
    {
        var spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Polygon,
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326 },
            Bbox = new MetadataV2Bbox { West = -10, South = -10, East = 10, North = 10 }
        };
        return new TestMetadataV2GraphBuilder()
            .AddResource(
                ResourceId,
                "Parcels Dataset",
                spatial: spatial,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "secret_status", Type = MetadataV2FieldType.String, Nullable = true }
                ])
            .AddStorageBinding("bind-parcels", ResourceId, "public.parcels", storageLayerId: StorageLayerId)
            .AddResource("res-same-storage", "Dataset On The Same Storage Layer")
            .AddStorageBinding("bind-same-storage", "res-same-storage", "public.same_storage", storageLayerId: StorageLayerId)
            .AddService(ServiceId, "Parcels")
            .AddPublication("pub-parcels", ServiceId, ResourceId, layerIndex: 0, storageBindingId: "bind-parcels")
            .BuildProvider();
    }

    private sealed class RenderServiceSpec
    {
        public IFieldMaskSource? MaskSource { get; init; }
        public IStyleCatalog? StyleCatalog { get; init; }
        public required IRasterMapRenderer Renderer { get; init; }
    }
}
