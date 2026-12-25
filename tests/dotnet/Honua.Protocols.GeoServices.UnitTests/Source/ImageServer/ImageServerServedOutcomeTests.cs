// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerServedOutcomeTests
{
    private const string ReaderRole = "imagery-reader";
    private const int StorageLayerId = 7;

    [UnitTheory]
    [InlineData(null, 0)]
    [InlineData(ReaderRole, 1)]
    [Operation(Operations.Query)]
    public async Task ServiceWithARestrictedRaster_RecordsAnAuthenticationFailureOnlyWhenNoRasterIsServed(
        string? secondRole, int expectedFailures)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("first", "first", MetadataV2ObjectType.RasterDataset, accessPolicy: PolicyFor(ReaderRole))
            .AddResource("second", "second", MetadataV2ObjectType.RasterDataset, accessPolicy: PolicyFor(secondRole))
            .AddStorageBinding("first-binding", "first", "first", storageLayerId: 1)
            .AddStorageBinding("second-binding", "second", "second", storageLayerId: 2)
            .AddService("imagery", "imagery", protocols: [ServiceProtocols.ImageServer])
            .AddPublication("first-layer", "imagery", "first", layerIndex: 0, storageBindingId: "first-binding")
            .AddPublication("second-layer", "imagery", "second", layerIndex: 1, storageBindingId: "second-binding")
            .BuildProvider();
        var audit = Substitute.For<IAuditLog>();
        var context = CreateContext(graph, audit);
        var resolver = new MetadataV2ImageServerLayerResolver(
            new ResourceValidator(graph), graph, Substitute.For<IRasterStore>());
        var middleware = new AuditLogMiddleware(
            async request =>
            {
                var resolution = await resolver.ResolveFirstAccessibleLayerAsync(
                    "imagery", request, AuthorizationOperation.Query, CancellationToken.None);
                await (resolution.ErrorResult ?? Results.Text("image")).ExecuteAsync(request);
            },
            new DefaultAuditActionResolver());

        await middleware.InvokeAsync(context);

        await audit.Received(expectedFailures).RecordAsync(
            Arg.Is<AuditEvent>(item => item.Action == "auth.failure"), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task SecondaryRasterReadableThroughOneOfItsServices_LeavesNoErrorCode()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("terrain", "terrain", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("terrain-binding", "terrain", "terrain", storageLayerId: StorageLayerId)
            .AddService("a-restricted", "a-restricted", protocols: [ServiceProtocols.ImageServer], accessPolicy: PolicyFor(ReaderRole))
            .AddService("b-open", "b-open", protocols: [ServiceProtocols.ImageServer], accessPolicy: PolicyFor(null))
            .AddPublication("restricted-layer", "a-restricted", "terrain", layerIndex: 0, storageBindingId: "terrain-binding")
            .AddPublication("open-layer", "b-open", "terrain", layerIndex: 0, storageBindingId: "terrain-binding")
            .BuildProvider();
        var context = CreateContext(graph, Substitute.For<IAuditLog>());

        var refusal = await ImageServerCatalogSecurity.AuthorizeSecondaryLayerReadAsync(
            context, StorageLayerId, CancellationToken.None);

        refusal.Should().BeNull();
        ServedOutcome.ErrorCode(context).Should().BeNull();
    }

    private static AccessPolicy PolicyFor(string? role)
        => role is null ? new() { AllowAnonymous = true } : new() { AllowAnonymous = false, AllowedRoles = [role] };

    private static DefaultHttpContext CreateContext(IMetadataV2GraphProvider graph, IAuditLog audit)
        => ImageServerTestFixtures.CreateContext("/rest/services/imagery/ImageServer/exportImage", services =>
        {
            services.AddLogging();
            services.AddValidationServices();
            services.AddSingleton(graph);
            services.AddSingleton(audit);
        });
}
