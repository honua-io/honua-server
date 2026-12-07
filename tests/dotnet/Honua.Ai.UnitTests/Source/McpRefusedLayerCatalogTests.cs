// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Discovery;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// A layer the caller is refused by a stored object-ID mask is left out of the catalog; describing it directly is still refused.
public sealed class McpRefusedLayerCatalogTests
{
    private const string RefusedLayer = "Roads";

    private static readonly ClaimsPrincipal Principal = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "reader"), new Claim(ClaimTypes.Role, "scoped-reader")], "Test"));

    [UnitTest]
    public async Task ReadablePublications_WithOneLayerRefused_ListTheOtherLayer()
    {
        using var services = CreateServices();
        var snapshot = await services.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync(CancellationToken.None);

        var publications = await ReadableMetadataCatalog.GetPublicationsAsync(
            CreateContext(services), snapshot, CancellationToken.None);

        publications.Select(publication => publication.Resource.Metadata.Name).Should().Equal("Parcels");
    }

    [UnitTest]
    public async Task DescribeLayer_OnTheRefusedLayer_IsDenied()
    {
        using var services = CreateServices();
        var tool = new DescribeLayerTool(Substitute.For<IGeoprocessingJobService>(), NullLogger<DescribeLayerTool>.Instance);
        using var arguments = JsonDocument.Parse("""{"serviceId":"svc","serviceLayerIndex":1,"includeRowCount":false}""");

        var describe = () => tool.InvokeAsync(CreateContext(services), arguments.RootElement, CancellationToken.None);

        await describe.Should().ThrowAsync<ResourceAccessDeniedException>();
    }

    private static ServiceProvider CreateServices()
    {
        MetadataV2Field[] fields = [new() { Name = "name", Type = MetadataV2FieldType.String }];
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("parcels", "Parcels", fields: fields)
            .AddResource("roads", RefusedLayer, fields: fields)
            .AddStorageBinding("parcels-binding", "parcels", "parcels", storageLayerId: 42)
            .AddStorageBinding("roads-binding", "roads", "roads", storageLayerId: 43)
            .AddService("svc", "City")
            .AddPublication("parcels-pub", "svc", "parcels", layerIndex: 0, storageBindingId: "parcels-binding")
            .AddPublication("roads-pub", "svc", "roads", layerIndex: 1, storageBindingId: "roads-binding")
            .Build();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call => MasksFor(call.Arg<MetadataV2Object>()));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton(masks);
        services.AddScoped(_ => Substitute.For<ITenantContext>());
        return services.BuildServiceProvider();
    }

    private static Task<ImmutableArray<string>> MasksFor(MetadataV2Object resource)
        => resource.Metadata.Name == RefusedLayer
            ? Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException())
            : Task.FromResult(ImmutableArray<string>.Empty);

    private static DefaultHttpContext CreateContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext { User = Principal, RequestServices = services };
        services.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
        return context;
    }
}
