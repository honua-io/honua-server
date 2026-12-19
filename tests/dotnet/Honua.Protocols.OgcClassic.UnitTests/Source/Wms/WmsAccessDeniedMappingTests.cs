// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Protocol(TestProtocols.Wms13)]
public sealed class WmsAccessDeniedMappingTests
{
    private readonly ISqlFilterTranslator _sql = Substitute.For<ISqlFilterTranslator>();

    [UnitTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task HandleWms_GetFeatureInfo_WhenReaderRefusesAccess_Returns403XmlReport()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<QueryResult<Feature>>(new ResourceAccessDeniedException()));
        await using var sp = WmsCqlAndHtmlTests.BuildWmsServices(WmsCqlAndHtmlTests.CreateResource(), reader, _sql);

        var (status, contentType, body) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(
            sp,
            "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetFeatureInfo&LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName
            + "&QUERY_LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName
            + "&STYLES=&CRS=CRS:84&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&I=32&J=32&INFO_FORMAT=application/json");

        status.Should().Be(StatusCodes.Status403Forbidden);
        contentType.Should().Contain("xml");
        Encoding.UTF8.GetString(body).Should().Contain("AccessDenied");
    }

    [UnitTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task HandleWms_GetMap_WithInImageExceptions_WhenReaderRefusesAccess_Returns403XmlReport()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<QueryResult<Feature>>(new ResourceAccessDeniedException()));
        await using var sp = WmsCqlAndHtmlTests.BuildWmsServices(WmsCqlAndHtmlTests.CreateResource(), reader, _sql);

        var (status, contentType, body) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(
            sp,
            "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName
            + "&STYLES=&CRS=CRS:84&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&FORMAT=image/png&EXCEPTIONS=INIMAGE");

        status.Should().Be(StatusCodes.Status403Forbidden);
        contentType.Should().Contain("xml");
        Encoding.UTF8.GetString(body).Should().Contain("AccessDenied");
    }
}
