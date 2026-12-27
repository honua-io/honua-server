// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Records;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Records;

[Protocol(TestProtocols.OgcApiRecords)]
public sealed class OgcRecordsPublicationTenantTests
{
    [UnitTheory]
    [InlineData(null)]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public async Task Records_PublicationScopedTenant_OnlyMatchingTenantSeesRecords(string? tenantId)
    {
        using var services = CreateServices(tenantId, includeVisibleSecondary: false);
        using var response = await SearchAsync(services);
        var ids = response.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("id").GetString()).ToArray();

        ids.Should().Contain("layer:public-publication");
        if (tenantId == "tenant-b")
        {
            ids.Should().Contain("layer:private-publication").And.Contain("service:private-service");
        }
        else
        {
            ids.Should().NotContain("layer:private-publication").And.NotContain("service:private-service");
            using var item = await GetItemAsync(services, "layer:private-publication");
            item.Status.Should().Be(StatusCodes.Status404NotFound);
        }
    }

    [UnitTest]
    public async Task Records_HiddenPrimaryAndVisibleSecondary_UsesVisiblePublication()
    {
        using var services = CreateServices("tenant-a", includeVisibleSecondary: true);
        using var response = await SearchAsync(services);
        var feature = response.RootElement.GetProperty("features").EnumerateArray()
            .Single(value => value.GetProperty("id").GetString() == "layer:visible-publication");

        feature.GetRawText().Should().Contain("visible-service").And.NotContain("private-service");
        using var item = await GetItemAsync(services, "layer:visible-publication");
        item.Status.Should().Be(StatusCodes.Status200OK);
        item.Body.RootElement.GetRawText().Should().Contain("visible-service").And.NotContain("private-service");
    }

    [UnitTest]
    public async Task Records_SameServiceNameAcrossUnscopedAndTenant_ProducesDistinctIsolatedServiceRecords()
    {
        var graph = BuildSameNameTenantGraph();
        using var services = CreateServicesForGraph(graph, "tenant-a");
        using var response = await SearchAsync(services);
        var serviceFeatures = response.RootElement.GetProperty("features").EnumerateArray()
            .Where(feature => feature.GetProperty("properties").GetProperty("type").GetString() == "service")
            .ToArray();

        serviceFeatures.Select(feature => feature.GetProperty("id").GetString())
            .Should().BeEquivalentTo(["service:shared", "service:tenant-a:shared"]);

        var unscoped = serviceFeatures.Single(feature => feature.GetProperty("id").GetString() == "service:shared");
        var tenantScoped = serviceFeatures.Single(feature => feature.GetProperty("id").GetString() == "service:tenant-a:shared");
        ReadLayerIds(unscoped).Should().Equal("pub-unscoped");
        ReadLayerIds(tenantScoped).Should().Equal("pub-tenant-a");

        using var unscopedItem = await GetItemAsync(services, "service:shared");
        using var tenantItem = await GetItemAsync(services, "service:tenant-a:shared");
        unscopedItem.Status.Should().Be(StatusCodes.Status200OK);
        tenantItem.Status.Should().Be(StatusCodes.Status200OK);
        ReadLayerIds(tenantItem.Body.RootElement).Should().Equal("pub-tenant-a");
    }

    [UnitTest]
    public async Task Records_SameServiceNameAcrossFolders_ProducesDistinctFolderQualifiedRecords()
    {
        var graph = BuildSameNameFolderGraph();
        using var services = CreateServicesForGraph(graph, tenantId: null);
        using var response = await SearchAsync(services);
        var serviceFeatures = response.RootElement.GetProperty("features").EnumerateArray()
            .Where(feature => feature.GetProperty("properties").GetProperty("type").GetString() == "service")
            .ToArray();

        serviceFeatures.Select(feature => feature.GetProperty("id").GetString())
            .Should().BeEquivalentTo(["service:shared", "service:ops/shared"]);

        var root = serviceFeatures.Single(feature => feature.GetProperty("id").GetString() == "service:shared");
        var folder = serviceFeatures.Single(feature => feature.GetProperty("id").GetString() == "service:ops/shared");
        ReadLayerIds(root).Should().Equal("pub-root");
        ReadLayerIds(folder).Should().Equal("pub-folder");
        folder.GetRawText().Should().Contain("/rest/services/ops/shared/FeatureServer");

        using var folderItem = await GetItemAsync(services, "service:ops/shared");
        folderItem.Status.Should().Be(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task Records_SameServiceNameInHiddenOtherTenant_KeepsUnqualifiedIdForVisibleTenant()
    {
        var graph = BuildTwoPrivateTenantsSameNameGraph();
        using var services = CreateServicesForGraph(graph, "tenant-a");
        using var response = await SearchAsync(services);
        var serviceIds = response.RootElement.GetProperty("features").EnumerateArray()
            .Where(feature => feature.GetProperty("properties").GetProperty("type").GetString() == "service")
            .Select(feature => feature.GetProperty("id").GetString())
            .ToArray();

        serviceIds.Should().Equal("service:shared");
    }

    private static MetadataV2Graph BuildSameNameTenantGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-unscoped", "unscoped-ds", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource("res-tenant-a", "tenant-a-ds", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-unscoped", "res-unscoped", "unscoped", storageLayerId: 1)
            .AddStorageBinding("bind-tenant-a", "res-tenant-a", "tenant_a", storageLayerId: 2)
            .AddService("svc-unscoped", "shared", protocols: ["FeatureServer"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("svc-tenant-a", "shared", protocols: ["FeatureServer"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-unscoped", "svc-unscoped", "res-unscoped", layerIndex: 1, storageBindingId: "bind-unscoped")
            .AddPublication("pub-tenant-a", "svc-tenant-a", "res-tenant-a", layerIndex: 2, storageBindingId: "bind-tenant-a")
            .Build();
        return graph with
        {
            Services = graph.Services.Select(service => service.Metadata.Id == "svc-tenant-a"
                ? service with { Metadata = service.Metadata with { Tenant = "tenant-a" } }
                : service).ToArray()
        };
    }

    private static MetadataV2Graph BuildTwoPrivateTenantsSameNameGraph()
    {
        var graph = BuildSameNameTenantGraph();
        return graph with
        {
            Services = graph.Services.Select(service => service.Metadata.Id == "svc-unscoped"
                ? service with { Metadata = service.Metadata with { Tenant = "tenant-b" } }
                : service).ToArray()
        };
    }

    private static MetadataV2Graph BuildSameNameFolderGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-root", "root-ds", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource("res-folder", "folder-ds", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-root", "res-root", "root", storageLayerId: 1)
            .AddStorageBinding("bind-folder", "res-folder", "folder", storageLayerId: 2)
            .AddService("svc-root", "shared", protocols: ["FeatureServer"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("svc-folder", "shared", protocols: ["FeatureServer"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-root", "svc-root", "res-root", layerIndex: 1, storageBindingId: "bind-root")
            .AddPublication("pub-folder", "svc-folder", "res-folder", layerIndex: 2, storageBindingId: "bind-folder")
            .Build();
        var opsFolder = new MetadataV2Folder
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "folder-ops", Name = "ops" }
        };
        return graph with
        {
            Folders = [opsFolder],
            Services = graph.Services.Select(service => service.Metadata.Id == "svc-folder"
                ? service with { FolderId = "folder-ops" }
                : service).ToArray()
        };
    }

    private static ServiceProvider CreateServicesForGraph(MetadataV2Graph graph, string? tenantId)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        return new ServiceCollection().AddLogging().AddValidationServices()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ITenantContext>(tenant)
            .AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph))
            .BuildServiceProvider();
    }

    private static string?[] ReadLayerIds(JsonElement feature)
        => feature.GetProperty("properties").GetProperty("layerIds").EnumerateArray()
            .Select(element => element.GetString())
            .ToArray();

    private static ServiceProvider CreateServices(string? tenantId, bool includeVisibleSecondary)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource("private-resource", "private-dataset", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource("public-resource", "public-dataset", accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("private-binding", "private-resource", "private", storageLayerId: 1)
            .AddStorageBinding("public-binding", "public-resource", "public", storageLayerId: 2)
            .AddService("private-service", "private-service", protocols: ["FeatureServer"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("public-service", "public-service", protocols: ["FeatureServer"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("private-publication", "private-service", "private-resource", layerIndex: 1, storageBindingId: "private-binding", isPrimary: true)
            .AddPublication("public-publication", "public-service", "public-resource", layerIndex: 2, storageBindingId: "public-binding");
        if (includeVisibleSecondary)
        {
            builder.AddService("visible-service", "visible-service", protocols: ["FeatureServer"], accessPolicy: new AccessPolicy { AllowAnonymous = true })
                .AddPublication("visible-publication", "visible-service", "private-resource", layerIndex: 1, storageBindingId: "private-binding");
        }
        var graph = builder.Build();
        graph = graph with
        {
            Publications = graph.Publications.Select(publication => publication.Metadata.Id == "private-publication"
                ? publication with { Metadata = publication.Metadata with { Tenant = "tenant-b" } }
                : publication).ToArray()
        };
        MetadataV2GraphValidator.Validate(graph).IsValid.Should().BeTrue();
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        return new ServiceCollection().AddLogging().AddValidationServices()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<ITenantContext>(tenant)
            .AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph))
            .BuildServiceProvider();
    }

    private static async Task<JsonDocument> SearchAsync(ServiceProvider services)
    {
        var context = Context(services);
        var provider = services.GetRequiredService<IMetadataV2GraphProvider>();
        var method = typeof(OgcRecordsEndpoints).GetMethod("HandleGetItems", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = await (Task<IResult>)method.Invoke(null,
            ["honua-catalog", context, null, null, null, 100, null, null, null, null, null, provider])!;
        await result.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    private static async Task<ItemResponse> GetItemAsync(ServiceProvider services, string id)
    {
        var context = Context(services);
        var provider = services.GetRequiredService<IMetadataV2GraphProvider>();
        var method = typeof(OgcRecordsEndpoints).GetMethod("HandleGetItem", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = await (Task<IResult>)method.Invoke(null, ["honua-catalog", id, context, null, provider])!;
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return new ItemResponse(context.Response.StatusCode, await JsonDocument.ParseAsync(context.Response.Body));
    }

    private static DefaultHttpContext Context(IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("honua.example");
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed record ItemResponse(int Status, JsonDocument Body) : IDisposable
    {
        public void Dispose() => Body.Dispose();
    }
}
