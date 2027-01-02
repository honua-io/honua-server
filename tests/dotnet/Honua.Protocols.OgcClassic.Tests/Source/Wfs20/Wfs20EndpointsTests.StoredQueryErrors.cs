// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeatureById_NonNumericQualifiedId_ReturnsInvalidParameterValue()
    {
        const string featureId = "test.Test_Layer.abc";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}&ID={Uri.EscapeDataString(featureId)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeStoredQueries")]
    public async Task Wfs_DescribeStoredQueries_UnknownId_ReturnsInvalidParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DescribeStoredQueries&VERSION=2.0.0&STOREDQUERY_ID=urn:honua:test:no-such-query");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"storedquery_id\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DropStoredQuery")]
    public async Task Wfs_DropStoredQuery_MissingId_ReturnsMissingParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DropStoredQuery&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"MissingParameterValue\"");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_WithManagedStoredQuery_ReturnsOnlyMatchingValues()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var matchedMarker = $"StoredQueryMatched_{Guid.NewGuid():N}";
        var unmatchedMarker = $"StoredQueryUnmatched_{Guid.NewGuid():N}";
        var storedQueryId = $"urn:honua:test:gpv:{Guid.NewGuid():N}";
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, matchedMarker);
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, unmatchedMarker);
        await CreateStaticFilterStoredQueryAsync(fixture, storedQueryId, matchedMarker);

        try
        {
            var kvpResponse = await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(storedQueryId)}&TYPENAMES=Test_Layer&VALUEREFERENCE=name");
            var kvpContent = await kvpResponse.Content.ReadAsStringAsync();
            kvpResponse.StatusCode.Should().Be(HttpStatusCode.OK, kvpContent);
            kvpContent.Should().Contain(matchedMarker).And.NotContain(unmatchedMarker).And.Contain("numberMatched=\"1\"");

            var postBody = $$"""
                <wfs:GetPropertyValue service="WFS" version="2.0.0" valueReference="name"
                    xmlns:wfs="http://www.opengis.net/wfs/2.0">
                  <wfs:StoredQuery id="{{storedQueryId}}" />
                </wfs:GetPropertyValue>
                """;
            using var postContent = new StringContent(postBody, Encoding.UTF8, "application/xml");
            var postResponse = await fixture.Client.PostAsync("/wfs", postContent);
            var postXml = await postResponse.Content.ReadAsStringAsync();
            postResponse.StatusCode.Should().Be(HttpStatusCode.OK, postXml);
            postXml.Should().Contain(matchedMarker).And.NotContain(unmatchedMarker).And.Contain("numberMatched=\"1\"");
        }
        finally
        {
            await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=DropStoredQuery&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(storedQueryId)}");
        }
    }

    private static async Task CreateStaticFilterStoredQueryAsync(
        WebAppFixture fixture, string storedQueryId, string expectedName)
    {
        var createBody = $$"""
            <wfs:CreateStoredQuery service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:StoredQueryDefinition id="{{storedQueryId}}">
                <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                    language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
                  <wfs:Query typeNames="Test_Layer">
                    <fes:Filter><fes:PropertyIsEqualTo>
                      <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{expectedName}}</fes:Literal>
                    </fes:PropertyIsEqualTo></fes:Filter>
                  </wfs:Query>
                </wfs:QueryExpressionText>
              </wfs:StoredQueryDefinition>
            </wfs:CreateStoredQuery>
            """;
        using var createContent = new StringContent(createBody, Encoding.UTF8, "application/xml");
        var createResponse = await fixture.Client.PostAsync("/wfs", createContent);
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK, await createResponse.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_WithUnknownStoredQueryId_ReturnsInvalidParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&STOREDQUERY_ID=urn:honua:test:no-such-gpv&TYPENAMES=Test_Layer&VALUEREFERENCE=name");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"storedquery_id\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_WithoutTypeNamesOrResourceId_ReturnsMissingParameterValue()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&VALUEREFERENCE=name");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"MissingParameterValue\"");
        content.Should().Contain("locator=\"typeNames\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "CreateStoredQuery")]
    public async Task Wfs_CreateStoredQuery_UnsupportedQueryClausesOrMultipleQueries_ReturnsOperationNotSupported()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        (string Xml, string ExpectedLocator)[] cases =
        [
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\"><wfs:PropertyName>name</wfs:PropertyName></wfs:Query>"), "PropertyName"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\"><fes:SortBy><fes:SortProperty><fes:ValueReference>name</fes:ValueReference></fes:SortProperty></fes:SortBy></wfs:Query>"), "SortBy"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\" srsName=\"urn:ogc:def:crs:EPSG::3857\" />"), "srsName"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\" aliases=\"a\" />"), "aliases"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\" featureVersion=\"1\" />"), "featureVersion"),
            (BuildCreateStoredQueryXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}",
                "<wfs:Query typeNames=\"Test_Layer\" /><wfs:Query typeNames=\"Related_Test_Layer_1\" />"), "Query"),
            (BuildMultipleQueryExpressionTextXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}"), "QueryExpressionText"),
            (BuildMultipleStoredQueryDefinitionsXml($"urn:honua:test:unsupported:{Guid.NewGuid():N}"), "StoredQueryDefinition")
        ];

        foreach (var (xml, expectedLocator) in cases)
        {
            using var body = new StringContent(xml, Encoding.UTF8, "application/xml");
            using var response = await fixture.Client.PostAsync("/wfs", body);
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
            content.Should().Contain("ExceptionReport");
            content.Should().Contain("exceptionCode=\"OperationNotSupported\"");
            content.Should().Contain($"locator=\"{expectedLocator}\"");
        }
    }

    private static string BuildCreateStoredQueryXml(string storedQueryId, string queryMarkup) => $$"""
        <wfs:CreateStoredQuery service="WFS" version="2.0.0"
            xmlns:wfs="http://www.opengis.net/wfs/2.0"
            xmlns:fes="http://www.opengis.net/fes/2.0">
          <wfs:StoredQueryDefinition id="{{storedQueryId}}">
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              {{queryMarkup}}
            </wfs:QueryExpressionText>
          </wfs:StoredQueryDefinition>
        </wfs:CreateStoredQuery>
        """;

    private static string BuildMultipleQueryExpressionTextXml(string storedQueryId) => $$"""
        <wfs:CreateStoredQuery service="WFS" version="2.0.0"
            xmlns:wfs="http://www.opengis.net/wfs/2.0">
          <wfs:StoredQueryDefinition id="{{storedQueryId}}">
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:QueryExpressionText>
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:QueryExpressionText>
          </wfs:StoredQueryDefinition>
        </wfs:CreateStoredQuery>
        """;

    private static string BuildMultipleStoredQueryDefinitionsXml(string storedQueryIdPrefix) => $$"""
        <wfs:CreateStoredQuery service="WFS" version="2.0.0"
            xmlns:wfs="http://www.opengis.net/wfs/2.0">
          <wfs:StoredQueryDefinition id="{{storedQueryIdPrefix}}:1">
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:QueryExpressionText>
          </wfs:StoredQueryDefinition>
          <wfs:StoredQueryDefinition id="{{storedQueryIdPrefix}}:2">
            <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:QueryExpressionText>
          </wfs:StoredQueryDefinition>
        </wfs:CreateStoredQuery>
        """;

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "ListStoredQueries")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeStoredQueries")]
    [InterfaceOperation(TestProtocols.Wfs20, "CreateStoredQuery")]
    [InterfaceOperation(TestProtocols.Wfs20, "DropStoredQuery")]
    public async Task Wfs_StoredQueryOperations_TransientDatabaseFailure_ReturnServiceUnavailable()
    {
        await using var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IWfsStoredQueryStore>(new TransientFailingStoredQueryStore())
            .ShareSchemaWith(_fixture);
        await fixture.InitializeAsync();

        var listResponse = await fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=ListStoredQueries&VERSION=2.0.0");
        listResponse.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await listResponse.Content.ReadAsStringAsync());

        var describeResponse = await fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DescribeStoredQueries&VERSION=2.0.0");
        describeResponse.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await describeResponse.Content.ReadAsStringAsync());

        const string createBody = """
            <wfs:CreateStoredQuery service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0">
              <wfs:StoredQueryDefinition id="urn:honua:test:outage-check">
                <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                    language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
                  <wfs:Query typeNames="Test_Layer" />
                </wfs:QueryExpressionText>
              </wfs:StoredQueryDefinition>
            </wfs:CreateStoredQuery>
            """;
        using var createContent = new StringContent(createBody, Encoding.UTF8, "application/xml");
        var createResponse = await fixture.Client.PostAsync("/wfs", createContent);
        createResponse.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await createResponse.Content.ReadAsStringAsync());

        var dropResponse = await fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DropStoredQuery&VERSION=2.0.0&STOREDQUERY_ID=urn:honua:test:outage-check");
        dropResponse.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await dropResponse.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    public async Task Wfs_DescribeFeatureType_TransientDatabaseFailure_ReturnsServiceUnavailable()
    {
        var metadataProvider = new ToggleableFailingMetadataProvider(BuildProjectedMetadataProvider());
        await using var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IMetadataV2GraphProvider>(metadataProvider)
            .ShareSchemaWith(_fixture);
        await fixture.InitializeAsync();
        metadataProvider.FailNextCalls = true;

        const string describeBody = """
            <wfs:DescribeFeatureType service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" />
            """;
        using var describeContent = new StringContent(describeBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", describeContent);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, await response.Content.ReadAsStringAsync());
    }

    private static PostgresException CreateTransientOutageException()
        => new("terminating connection due to administrator command", "FATAL", "FATAL", "57P01");

    private sealed class TransientFailingStoredQueryStore : IWfsStoredQueryStore
    {
        public Task<IReadOnlyList<string>> ListAsync(string scope, CancellationToken cancellationToken)
            => Task.FromException<IReadOnlyList<string>>(CreateTransientOutageException());

        public Task<string?> GetAsync(WfsStoredQueryKey key, CancellationToken cancellationToken)
            => Task.FromException<string?>(CreateTransientOutageException());

        public Task<WfsStoredQueryCreateResult> TryCreateAsync(WfsStoredQueryEntry entry, CancellationToken cancellationToken)
            => Task.FromException<WfsStoredQueryCreateResult>(CreateTransientOutageException());

        public Task<bool> DeleteAsync(WfsStoredQueryKey key, CancellationToken cancellationToken)
            => Task.FromException<bool>(CreateTransientOutageException());
    }

    private sealed class ToggleableFailingMetadataProvider(IMetadataV2GraphProvider inner) : IMetadataV2GraphProvider
    {
        public bool FailNextCalls { get; set; }

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => FailNextCalls
                ? ValueTask.FromException<MetadataV2GraphSnapshot>(CreateTransientOutageException())
                : inner.GetCurrentAsync(cancellationToken);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => FailNextCalls
                ? ValueTask.FromException<MetadataV2GraphSnapshot?>(CreateTransientOutageException())
                : inner.GetByRevisionAsync(revision, cancellationToken);
    }
}
