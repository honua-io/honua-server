// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20UnsupportedCqlFilterTests
{
    [UnitTheory]
    [InlineData("2.0.0", "CQL_FILTER=name%3D%27A%27", "cql_filter")]
    [InlineData("2.0.0", "VIEWPARAMS=region:oahu", "viewparams")]
    [InlineData("1.1.0", "CQL_FILTER=name%3D%27A%27", "cql_filter")]
    [InlineData("1.1.0", "VIEWPARAMS=region:oahu", "viewparams")]
    [Operation(Operations.ErrorHandling)]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [Endpoint("POST /wfs")]
    public async Task PostTransaction_RowSelectionParameterInUrl_IsRefused(
        string version,
        string queryString,
        string expectedLocator)
    {
        var (status, body) = await PostTransactionAsync(version, queryString);

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("InvalidParameterValue").And.Contain($"locator=\"{expectedLocator}\"");
    }

    [UnitTheory]
    [InlineData("CQL_FILTER=")]
    [InlineData("VIEWPARAMS=%20")]
    [Operation(Operations.ErrorHandling)]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [Endpoint("POST /wfs")]
    public async Task PostTransaction_BlankRowSelectionParameter_BehavesAsIfAbsent(string queryString)
    {
        var withoutParameter = await PostTransactionAsync("2.0.0", string.Empty);

        var withBlankParameter = await PostTransactionAsync("2.0.0", queryString);

        withBlankParameter.Status.Should().Be(withoutParameter.Status, withBlankParameter.Body);
        withBlankParameter.Body.Should().NotContain("cql_filter").And.NotContain("viewparams");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("POST /wfs")]
    public async Task PostGetPropertyValue_CqlFilterOnFilteredStoredQuery_NamesTheStoredQuery()
    {
        const string storedQueryId = "urn:test:filtered";
        var storedQueries = new InMemoryWfsStoredQueryStore();
        await Wfs20StoredQueryParameterIsolationTests.SeedManagedQueryAsync(storedQueries, storedQueryId);
        await using var services = Wfs20StoredQuerySubstitutionTests.CreateServices(storedQueries);
        const string xml = $"""
            <wfs:GetPropertyValue xmlns:wfs="http://www.opengis.net/wfs/2.0" service="WFS" version="2.0.0" valueReference="name">
              <wfs:StoredQuery id="{storedQueryId}">
                <wfs:Parameter name="version">v42</wfs:Parameter>
              </wfs:StoredQuery>
            </wfs:GetPropertyValue>
            """;

        var (status, body) = await Wfs20StoredQueryParameterIsolationTests.PostXmlAsync(
            services,
            Wfs20StoredQuerySubstitutionTests.CreateHandler(_ => { }),
            (xml, "?CQL_FILTER=name%3D%27A%27"));

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain(storedQueryId).And.Contain("defines its own filter").And.Contain("cql_filter");
    }

    private static async Task<(int Status, string Body)> PostTransactionAsync(string version, string queryString)
    {
        await using var services = Wfs20StoredQuerySubstitutionTests.CreateServices(new InMemoryWfsStoredQueryStore());
        var wfsNamespace = version == "2.0.0" ? "http://www.opengis.net/wfs/2.0" : "http://www.opengis.net/wfs";
        var xml = $"""
            <wfs:Transaction xmlns:wfs="{wfsNamespace}" service="WFS" version="{version}" />
            """;
        return await Wfs20StoredQueryParameterIsolationTests.PostXmlAsync(
            services,
            Wfs20StoredQuerySubstitutionTests.CreateHandler(_ => { }),
            (xml, "?" + queryString));
    }
}
