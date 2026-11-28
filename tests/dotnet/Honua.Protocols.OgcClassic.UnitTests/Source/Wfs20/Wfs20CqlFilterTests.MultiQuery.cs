// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20CqlFilterTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_MultiQueryKvpWithPropertyName_AppliesPerTypeCqlFilters()
    {
        var translated = new List<FilterExpression>();
        _sql.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call =>
            {
                var expr = call.Arg<FilterExpression>();
                translated.Add(expr);
                return new SqlFragment("population > 100", []);
            });
        var (handler, _) = CreateHandler(_ => { });
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, "population > 100;name = 'Honolulu'");

        var result = await handler.HandleGetFeatureAsync(
            context, "cities,cities", null, null, null, null, null, null, null, "name;population", null, null, CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status200OK, body);
        translated.Should().HaveCount(2);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_MultiQueryXmlWithMultipleCqlFilters_ReturnsInvalidParameterValue()
    {
        var (handler, _) = CreateHandler(_ => { });
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, "population > 100;name = 'Honolulu'");
        context.Items[Wfs20DispatcherEndpoint.ParsedXmlQueriesItemKey] = new Wfs20XmlQueryParameters[]
        {
            new("cities", null, null, null, null),
            new("cities", null, null, null, null)
        };

        var result = await handler.HandleGetFeatureAsync(
            context, "cities,cities", null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("InvalidParameterValue").And.Contain("cql_filter");
    }
}
