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
    [Endpoint("GET /wfs")]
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

        var response = await fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0");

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
