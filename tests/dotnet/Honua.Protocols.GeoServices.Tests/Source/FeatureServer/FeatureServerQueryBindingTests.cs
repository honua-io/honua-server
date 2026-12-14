// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerQueryBindingTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    [InlineData("count")]
    [InlineData("ids")]
    [InlineData("extent")]
    [InlineData("features")]
    public async Task HandleServiceQueryLayerAsync_ValidatedStorageLayer_DoesNotReloadBinding(string mode)
    {
        // Isolate binding lookups from graph reads for related fields, validation and provider routing.
        const int LayerWithoutRelationships = 1;
        var services = new RequestServices(fixture.GetService<IServiceProvider>(), fixture.GetService<IMetadataV2GraphProvider>());
        var context = CreateContext(services);
        var query = CreateQuery(mode);
        var accessor = fixture.GetService<IHttpContextAccessor>();
        var previous = accessor.HttpContext;
        // Supply the fixture schema normally set by TestSchemaMiddleware for an HTTP request.
        var previousSchema = SchemaContext.AmbientCurrentSchema;
        var schema = new SchemaContext { CurrentSchema = fixture.CurrentSchema };
        accessor.HttpContext = context;
        try
        {
            var (response, error) = await fixture.GetService<FeatureServerQueryHandler>().HandleServiceQueryLayerAsync(
                WebAppFixture.TestServiceId,
                LayerWithoutRelationships,
                query,
                context,
                fixture.GetService<ICommonQueryValidator>());

            error.Should().BeNull();
            response.Should().NotBeNull();
            response!.Count.HasValue.Should().Be(query.ReturnCountOnly || query.ReturnExtentOnly);
            (response.ObjectIds is not null).Should().Be(query.ReturnIdsOnly);
            (response.Features is not null).Should().Be(mode == "features");
            services.GraphReads.Should().Be(0);
        }
        finally
        {
            accessor.HttpContext = previous;
            schema.CurrentSchema = previousSchema;
        }
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "query-binding-test")],
                "Test"))
        };
        context.Request.Method = HttpMethods.Get;
        return context;
    }

    private static QueryParameters CreateQuery(string mode)
        => new()
        {
            Where = "1=1",
            ReturnCountOnly = mode == "count",
            ReturnIdsOnly = mode == "ids",
            ReturnExtentOnly = mode == "extent",
            ResultRecordCount = 100
        };

    private sealed class RequestServices(IServiceProvider inner, IMetadataV2GraphProvider graph)
        : IServiceProvider, IMetadataV2GraphProvider
    {
        public int GraphReads { get; private set; }

        public object? GetService(Type serviceType)
            => serviceType == typeof(IMetadataV2GraphProvider) ? this : inner.GetService(serviceType);

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            GraphReads++;
            return graph.GetCurrentAsync(cancellationToken);
        }

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => graph.GetByRevisionAsync(revision, cancellationToken);
    }
}
