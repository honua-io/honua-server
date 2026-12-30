// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

public sealed partial class Wfs20TransactionFieldMaskTests
{
    [UnitTest]
    public async Task HandleTransactionAsync_ExternalWriteWithFieldMask_MultipleInsertsOnSamePublication_Succeeds()
    {
        var connectionId = Guid.NewGuid();
        var snapshot = CreateExternalMaskedWfsSnapshot(connectionId);
        var provider = Substitute.For<IMetadataV2GraphProvider>();
        provider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

        var boundReader = Substitute.For<IFeatureReader>();
        var boundWriter = new StubOutboxFeatureWriter();
        var router = BoundSqlServerEditFixture.CreateRouter(connectionId, boundReader, boundWriter);
        var masks = CreateMaskSource("res-sql", "secret");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(provider);
        services.AddSingleton(router);
        services.AddSingleton(masks);
        using var sp = services.BuildServiceProvider();

        var context = BuildExternalInsertContext(sp);
        var handler = CreateExternalTransactionHandler(provider, boundReader);

        var result = await handler.HandleTransactionAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        boundWriter.ApplyCalls.Should().Be(1);
        await masks.Received(2).ResolveAsync(
            Arg.Is<MetadataV2Object>(r => r.Metadata.Id == "res-sql"),
            Arg.Any<CancellationToken>());
    }

    private static MetadataV2GraphSnapshot CreateExternalMaskedWfsSnapshot(Guid connectionId)
    {
        var bundle = BoundSqlServerEditFixture.CreateSnapshot(
            connectionId,
            new SourceBackedGraphSpec { Protocol = MetadataV2ServiceProtocols.Wfs20 });
        var updatedResources = bundle.Snapshot.Graph.Resources
            .Select(resource => resource with
            {
                SchemaFields =
                [
                    .. resource.SchemaFields,
                    new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
                ]
            })
            .ToArray();
        var graph = bundle.Snapshot.Graph with { Resources = updatedResources };
        return new MetadataV2GraphSnapshot(graph, bundle.Snapshot.Etag, bundle.Snapshot.LoadedAt);
    }

    private static DefaultHttpContext BuildExternalInsertContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = BoundSqlServerEditFixture.CreateEditorPrincipal("alice")
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:svc="http://honua.io/wfs/svc">
              <wfs:Insert>
                <svc:parcels><svc:name>first</svc:name></svc:parcels>
                <svc:parcels><svc:name>second</svc:name></svc:parcels>
                <svc:parcels><svc:name>third</svc:name></svc:parcels>
              </wfs:Insert>
            </wfs:Transaction>
            """));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Wfs20Handler CreateExternalTransactionHandler(
        IMetadataV2GraphProvider provider,
        IFeatureReader reader)
    {
        var translator = new FilterExpressionTranslator(Substitute.For<ISqlFilterTranslator>());
        var queryServices = new Wfs20QueryServices(
            reader,
            provider,
            new FilterExpressionService(translator),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            new QueryProcessor(translator, reader, NullLogger<QueryProcessor>.Instance, provider),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        return Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
    }
}
