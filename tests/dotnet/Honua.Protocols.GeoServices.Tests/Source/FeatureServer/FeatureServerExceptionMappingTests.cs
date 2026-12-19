// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerExceptionMappingTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WhenReaderThrowsUnexpectedInvalidOperation_ReturnsInternalServerError()
    {
        var fixture = CreateQueryFixture(() => new InvalidOperationException("unexpected query backend failure"));
        await fixture.InitializeAsync();

        try
        {
            var response = await fixture.Client.GetAsync("/rest/services/test/FeatureServer/0/query?where=1%3D1&f=json");

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);
            document.RootElement.TryGetProperty("error", out var error).Should().BeTrue($"body was: {content}");
            error.GetProperty("code").GetInt32().Should().Be(500);
            error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
            content.Should().NotContain("unexpected query backend failure");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WhenReaderThrowsKnownInvalidQueryInvalidOperation_ReturnsBadRequest()
    {
        var fixture = CreateQueryFixture(() => new InvalidOperationException("Invalid query syntax: malformed where clause"));
        await fixture.InitializeAsync();

        try
        {
            var response = await fixture.Client.GetAsync("/rest/services/test/FeatureServer/0/query?where=1%3D1&f=json");

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);
            document.RootElement.TryGetProperty("error", out var error).Should().BeTrue($"body was: {content}");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WhenReaderThrowsNotSupportedException_ReturnsBadRequest()
    {
        var fixture = CreateQueryFixture(() => new NotSupportedException(
            "Distance spatial filters require Point or MultiPoint geometry in the MySQL/MariaDB provider."));
        await fixture.InitializeAsync();

        try
        {
            var response = await fixture.Client.GetAsync("/rest/services/test/FeatureServer/0/query?where=1%3D1&f=json");

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);
            document.RootElement.TryGetProperty("error", out var error).Should().BeTrue($"body was: {content}");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
            content.Should().NotContain("Distance spatial filters require Point");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WhenProviderRouterReportsCapabilityMissing_ReturnsBadRequest()
    {
        // FeatureProviderQueryRouter throws InvalidOperationException("Feature provider 'X' does
        // not support Y operations.") when the resolved provider's capability bit is false (e.g.
        // outStatistics on MySQL/MariaDB which has SupportsStatistics=false). The IsClientSafe
        // check now matches "does not support" so capability mismatches surface as 400 instead
        // of falling through to 500.
        var fixture = CreateQueryFixture(() => new InvalidOperationException(
            "Feature provider 'mysql' does not support statistics operations."));
        await fixture.InitializeAsync();

        try
        {
            var response = await fixture.Client.GetAsync("/rest/services/test/FeatureServer/0/query?where=1%3D1&f=json");

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);
            document.RootElement.TryGetProperty("error", out var error).Should().BeTrue($"body was: {content}");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
            content.Should().NotContain("Feature provider 'mysql' does not support");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WhenServiceThrowsUnexpectedInvalidOperation_ReturnsInternalServerError()
    {
        var fixture = CreateRelatedRecordsFixture(() => new InvalidOperationException("unexpected related records failure"));
        await fixture.InitializeAsync();

        try
        {
            var response = await fixture.Client.GetAsync(
                "/rest/services/test/FeatureServer/0/queryRelatedRecords?objectIds=1&relationshipId=1");

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(500);
            error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
            content.Should().NotContain("unexpected related records failure");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public async Task QueryRelatedRecords_WhenServiceThrowsKnownInvalidQueryInvalidOperation_ReturnsBadRequest()
    {
        var fixture = CreateRelatedRecordsFixture(() => new InvalidOperationException("Invalid related query syntax: malformed where clause"));
        await fixture.InitializeAsync();

        try
        {
            var response = await fixture.Client.GetAsync(
                "/rest/services/test/FeatureServer/0/queryRelatedRecords?objectIds=1&relationshipId=1");

            // GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var content = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(content);
            var error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400);
            error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateQueryFixture(Func<Exception> exceptionFactory)
    {
        var reader = Substitute.For<IFeatureReader, IPagedFeatureReader, IStreamingFeatureStore>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<QueryResult<Feature>>(exceptionFactory()));
        ((IPagedFeatureReader)reader)
            .QueryPageAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PagedQueryResult<Feature>>(exceptionFactory()));
        ((IStreamingFeatureStore)reader)
            .StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ThrowingStream(exceptionFactory()));

        var provider = Substitute.For<IFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        provider.Reader.Returns(reader);

        return new WebAppFixture().ConfigureServices(services =>
        {
            services.AddSingleton<IFeatureReader>(reader);
            services.AddSingleton<IStreamingFeatureStore>((IStreamingFeatureStore)reader);
            services.AddSingleton<IFeatureDataProviderRegistry>(new FeatureDataProviderRegistry([provider]));
        });
    }

    private static async IAsyncEnumerable<Feature> ThrowingStream(Exception exception)
    {
        await Task.FromException(exception);
        yield break;
    }

    private static WebAppFixture CreateRelatedRecordsFixture(Func<Exception> exceptionFactory)
    {
        return new WebAppFixture()
            .ReplaceService<IRelatedRecordsService>(new ThrowingRelatedRecordsService(exceptionFactory));
    }

    private sealed class ThrowingRelatedRecordsService(Func<Exception> exceptionFactory) : IRelatedRecordsService
    {
        private readonly Func<Exception> _exceptionFactory = exceptionFactory ?? throw new ArgumentNullException(nameof(exceptionFactory));

        public RelatedQuery BuildRelatedQuery(
            QueryRelatedRecordsParameters queryParams,
            long[] objectIds,
            MetadataV2Relationship relationship,
            int relatedStorageLayerId,
            SqlFragment? sqlFilter)
        {
            throw _exceptionFactory();
        }

        public Task<QueryResult<Feature>> ExecuteRelatedQueryAsync(
            int layerId,
            RelatedQuery query,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(QueryResult<Feature>.Empty());
        }

        public GroupedRelatedRecords GroupRelatedRecords(
            QueryResult<Feature> result,
            long[] objectIds,
            MetadataV2Relationship relationship,
            string objectIdFieldName,
            bool returnGeometry,
            int? outputSrid,
            bool returnZ,
            bool returnM,
            int? geometryPrecision,
            double? maxAllowableOffset,
            ImmutableArray<string>? outFields,
            MetadataV2Object relatedResource,
            bool returnCountOnly = false)
        {
            return new GroupedRelatedRecords([], [], objectIdFieldName, null, null, false, false);
        }
    }
}
