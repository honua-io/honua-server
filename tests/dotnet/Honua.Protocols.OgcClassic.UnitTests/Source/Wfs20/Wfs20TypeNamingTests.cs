// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20TypeNamingTests
{
    private static readonly AccessPolicy Anonymous = new() { AllowAnonymous = true, AllowAnonymousWrite = true };

    [UnitTest]
    public async Task GetPublishedFeatureTypesAsync_SameSnapshot_ReusesNamesAndFiltersEachTenant()
    {
        var graph = TwoServicesPublishingRoads().Build();
        var provider = new TestMetadataV2GraphProvider(graph with
        {
            Services = graph.Services.Select(service => service.Metadata.Id == "svc-south"
                ? service with { Metadata = service.Metadata with { Tenant = "south" } }
                : service).ToArray()
        });

        var south = await GetPublishedFeatureTypesAsync(provider, "south");
        var north = await GetPublishedFeatureTypesAsync(provider, "north");
        south.Select(type => Read<string>(type, "QualifiedName")).Should().BeEquivalentTo("north:roads", "south:roads");
        var visible = north.Should().ContainSingle().Subject;
        Read<string>(visible, "QualifiedName").Should().Be("north:roads");
        var shared = south.Single(type => Read<string>(type, "QualifiedName") == "north:roads");
        visible.Should().NotBeSameAs(shared, "a descriptor may acquire a request-specific edit store");
        Read<object>(visible, "LocalName").Should().BeSameAs(Read<object>(shared, "LocalName"),
            "service-wide disambiguation is fixed for a snapshot");
    }

    [UnitTest]
    public async Task GetPublishedFeatureTypesAsync_ReplacementSnapshotWithSameRevision_RefreshesLayerNames()
    {
        var provider = TwoServicesPublishingRoads().BuildProvider();
        var original = await provider.GetCurrentAsync();
        _ = await GetPublishedFeatureTypesAsync(provider);
        var renamed = new TestMetadataV2GraphBuilder().WithRevision(original.Revision)
            .AddService("svc-north", "north", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous);
        provider.SetGraph(AddDataset(renamed, "svc-north", ("res-roads", "lanes", 1)).Build(), original.Etag);

        var current = (await GetPublishedFeatureTypesAsync(provider)).Should().ContainSingle().Subject;
        Read<string>(current, "QualifiedName").Should().Be("north:lanes");
    }

    [UnitTest]
    public async Task GetPublishedFeatureTypesAsync_ReleasedSnapshot_DoesNotRetainSnapshotOrNames()
    {
        var (snapshot, name) = await ReadRetiredSnapshotAsync();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        snapshot.IsAlive.Should().BeFalse();
        name.IsAlive.Should().BeFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Snapshot, WeakReference Name)> ReadRetiredSnapshotAsync()
    {
        var provider = TwoServicesPublishingRoads().BuildProvider();
        var types = await GetPublishedFeatureTypesAsync(provider);
        return (new WeakReference(await provider.GetCurrentAsync()), new WeakReference(Read<object>(types[0], "LocalName")));
    }

    [UnitTest]
    public async Task GetPublishedFeatureTypesAsync_LayerNamesCollidingInOneService_NamesEachTypeUniquely()
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-roads", "roads", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous);
        builder = AddDataset(builder, "svc-roads", ("res-space", "a b", 1));
        builder = AddDataset(builder, "svc-roads", ("res-underscore", "a_b", 2));

        var types = await GetPublishedFeatureTypesAsync(builder.BuildProvider());

        types.Select(type => Read<string>(type, "QualifiedName"))
            .Should().BeEquivalentTo("roads:a_b_res-space", "roads:a_b_res-underscore");
    }

    [UnitTest]
    public async Task GetPublishedFeatureTypesAsync_DatasetOnTwoServices_ListsOneTypeAndFeatureIdPrefixPerService()
    {
        var types = await GetPublishedFeatureTypesAsync(TwoServicesPublishingRoads().BuildProvider());

        types.Select(type => Read<string>(type, "QualifiedName")).Should().BeEquivalentTo("north:roads", "south:roads");
        types.Select(type => Read<string>(type, "FeatureIdPrefix")).Should().BeEquivalentTo("north.roads.", "south.roads.");
    }

    [UnitTheory]
    [InlineData("roads", "http://example.com/roads")]
    [InlineData("custom", "http://honua.io/wfs/roads")]
    public async Task GetPublishedFeatureTypesAsync_DeclaredNamespaceClashingWithService_UsesServiceNamespace(
        string declaredPrefix,
        string declaredUri)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-roads", "roads", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous)
            .AddService("svc-parks", "parks", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous)
            .AddResource("res-trails", "trails", accessPolicy: Anonymous, extensions: DeclaredNamespace(declaredPrefix, declaredUri))
            .AddStorageBinding("binding-trails", "res-trails", "test.layers.1", storageLayerId: 1)
            .AddPublication("pub-trails", "svc-parks", "res-trails", layerIndex: 1, storageBindingId: "binding-trails");

        var trails = (await GetPublishedFeatureTypesAsync(builder.BuildProvider())).Should().ContainSingle().Subject;

        Read<string>(trails, "QualifiedName").Should().Be("parks:trails");
        Read<string>(trails, "NamespaceUri").Should().Be("http://honua.io/wfs/parks");
    }

    [UnitTest]
    public async Task GetPublishedFeatureTypesAsync_HiddenLayerClaimsDeclaredTypeName_VisibleLayerNameDoesNotDependOnCaller()
    {
        var declared = DeclaredNamespace("cdf", "http://www.opengis.net/cite/data");
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-north", "north", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddService("svc-south", "south", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous)
            .AddResource("res-a-hidden", "points", fields: Fields(), extensions: declared)
            .AddStorageBinding("binding-hidden", "res-a-hidden", "test.layers.1", storageLayerId: 1)
            .AddPublication("pub-a-hidden", "svc-north", "res-a-hidden", layerIndex: 1, storageBindingId: "binding-hidden")
            .AddResource("res-visible", "points", fields: Fields(), accessPolicy: Anonymous, extensions: declared)
            .AddStorageBinding("binding-visible", "res-visible", "test.layers.2", storageLayerId: 2)
            .AddPublication("pub-visible", "svc-south", "res-visible", layerIndex: 2, storageBindingId: "binding-visible");

        var provider = builder.BuildProvider();
        var authenticated = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var all = await GetPublishedFeatureTypesAsync(provider, user: authenticated);
        all.Select(type => Read<string>(type, "QualifiedName")).Should().BeEquivalentTo("cdf:points", "south:points");

        var visible = (await GetPublishedFeatureTypesAsync(provider)).Should().ContainSingle().Subject;
        Read<string>(visible, "QualifiedName").Should().Be("south:points");
    }

    [UnitTest]
    public async Task FindFeatureIdOwner_NamesHoldingDots_PicksTheLongestTypePrefix()
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-roads", "roads", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous)
            .AddService("svc-roads-main", "roads.main", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous);
        builder = AddDataset(builder, "svc-roads", ("res-main", "main", 1));
        builder = AddDataset(builder, "svc-roads-main", ("res-x", "x", 2));
        var types = await GetPublishedFeatureTypesAsync(builder.BuildProvider());

        Read<string>(FindFeatureIdOwner(types, "roads.main.x.5")!, "QualifiedName").Should().Be("roads.main:x");
        Read<string>(FindFeatureIdOwner(types, "roads.main.5")!, "QualifiedName").Should().Be("roads:main");
        FindFeatureIdOwner(types, "parks.main.5").Should().BeNull();
    }

    [UnitTest]
    public async Task ParseResourceIds_IdOwnedByALongerTypePrefix_SkipsItForTheShorterType()
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-roads", "roads", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous);
        builder = AddDataset(builder, "svc-roads", ("res-a", "a", 1));
        builder = AddDataset(builder, "svc-roads", ("res-ab", "a.b", 2));
        var types = await GetPublishedFeatureTypesAsync(builder.BuildProvider());
        var shorterType = types.Single(type => Read<string>(type, "QualifiedName") == "roads:a");

        Read<ImmutableArray<long>?>(ParseResourceIds("roads.a.b.5,roads.a.3", shorterType), "ObjectIds")!.Value
            .Should().Equal(3L);
        Read<bool>(ParseResourceIds("roads.a.b.5", shorterType), "MatchesNothing").Should().BeTrue();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_TypeNameTwoServicesPublish_ReportsEachQualifiedName()
    {
        var provider = TwoServicesPublishingRoads().BuildProvider();
        var writer = Substitute.For<IFeatureWriter>();
        var handler = Wfs20WriteTestHandler.Create(provider, writer, Substitute.For<IFeatureReader>());
        var context = CreateTransactionContext(
            provider,
            "<wfs:Delete typeName=\"roads\"><fes:Filter><fes:ResourceId rid=\"north.roads.1\"/></fes:Filter></wfs:Delete>");

        var result = await handler.HandleTransactionAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        body.Should().Contain("north:roads").And.Contain("south:roads");
        writer.ReceivedCalls().Should().BeEmpty();
    }

    private static TestMetadataV2GraphBuilder TwoServicesPublishingRoads()
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-north", "north", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous)
            .AddService("svc-south", "south", protocols: [MetadataV2ServiceProtocols.Wfs20], accessPolicy: Anonymous);
        builder = AddDataset(builder, "svc-north", ("res-roads", "roads", 1));
        return builder.AddPublication("pub-south-roads", "svc-south", "res-roads", layerIndex: 1, storageBindingId: "binding-res-roads");
    }

    private static TestMetadataV2GraphBuilder AddDataset(
        TestMetadataV2GraphBuilder builder,
        string serviceId,
        (string Id, string Name, int StorageLayerId) dataset)
        => builder
            .AddResource(dataset.Id, dataset.Name, fields: Fields(), accessPolicy: Anonymous)
            .AddStorageBinding($"binding-{dataset.Id}", dataset.Id, $"test.layers.{dataset.StorageLayerId}", storageLayerId: dataset.StorageLayerId)
            .AddPublication($"pub-{dataset.Id}", serviceId, dataset.Id, layerIndex: dataset.StorageLayerId, storageBindingId: $"binding-{dataset.Id}");

    private static Dictionary<string, JsonElement> DeclaredNamespace(string prefix, string uri)
        => new()
        {
            ["wfs"] = JsonSerializer.SerializeToElement(new { @namespace = new { prefix, uri } })
        };

    private static MetadataV2Field[] Fields()
        =>
        [
            new MetadataV2Field
            {
                Name = "objectid",
                Type = MetadataV2FieldType.Integer,
                Nullable = false,
                SemanticRoles = ["id.primary"]
            },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
        ];

    private static async Task<object[]> GetPublishedFeatureTypesAsync(
        IMetadataV2GraphProvider provider, string? tenant = null, ClaimsPrincipal? user = null)
    {
        var handler = Wfs20WriteTestHandler.Create(provider, Substitute.For<IFeatureWriter>(), Substitute.For<IFeatureReader>());
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenant);
        using var services = new ServiceCollection()
            .AddSingleton(tenantContext)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        var method = typeof(Wfs20Handler).GetMethod("GetPublishedFeatureTypesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var context = new DefaultHttpContext { RequestServices = services, User = user ?? new ClaimsPrincipal() };
        var task = (Task)method.Invoke(handler, [context, CancellationToken.None])!;
        await task;
        return ((IEnumerable)task.GetType().GetProperty("Result")!.GetValue(task)!).Cast<object>().ToArray();
    }

    private static object? FindFeatureIdOwner(object[] types, string featureId)
    {
        var method = typeof(Wfs20Handler).GetMethod("FindFeatureIdOwner", BindingFlags.NonPublic | BindingFlags.Static)!;
        var typed = Array.CreateInstance(types[0].GetType(), types.Length);
        Array.Copy(types, typed, types.Length);
        return method.Invoke(null, [typed, featureId]);
    }

    private static object ParseResourceIds(string resourceIds, object queriedType)
    {
        var method = typeof(Wfs20Handler).GetMethod("ParseResourceIds", BindingFlags.NonPublic | BindingFlags.Static)!;
        return method.Invoke(null, [resourceIds, queriedType, false, false])!;
    }

    private static T Read<T>(object descriptor, string propertyName)
        => (T)descriptor.GetType().GetProperty(propertyName)!.GetValue(descriptor)!;

    private static DefaultHttpContext CreateTransactionContext(IMetadataV2GraphProvider provider, string action)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(provider);
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "<wfs:Transaction service=\"WFS\" version=\"2.0.0\" " +
            "xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" " +
            "xmlns:fes=\"http://www.opengis.net/fes/2.0\">" + action + "</wfs:Transaction>"));
        context.Response.Body = new MemoryStream();
        return context;
    }
}
