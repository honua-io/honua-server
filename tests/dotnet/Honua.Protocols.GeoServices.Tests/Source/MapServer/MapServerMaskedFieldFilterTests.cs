// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Protocol(TestProtocols.MapServer)]
public sealed class MapServerMaskedFieldFilterTests
{
    private const string ServicePath = $"/rest/services/{MapServerDynamicJoinTests.ServiceName}/MapServer";
    private const string MaskedField = "category";
    private const string UnknownField = "no_such_field";

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task Export_StaticGet_UsesValidatedSnapshotForSameResourceOnly()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ExportUrl());
        var masks = new RefusingFieldMaskSource();
        await AssertRefusedReturnsForbiddenAsync(masks, request);
        masks.SawSnapshot.Should().BeTrue();
        masks.SawSnapshotForCopy.Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task Export_DynamicGet_DoesNotReuseServiceSnapshotForMasks()
    {
        var url = ExportUrl(dynamicLayers: BuildDynamicLayer(MaskedField));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var masks = new RefusingFieldMaskSource();
        await AssertRefusedReturnsForbiddenAsync(masks, request);
        masks.SawSnapshot.Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/export")]
    public async Task Export_Post_DoesNotReuseServiceSnapshotForMasks()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ExportUrl())
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["format"] = "png" })
        };
        var masks = new RefusingFieldMaskSource();
        await AssertRefusedReturnsForbiddenAsync(masks, request);
        masks.SawSnapshot.Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public Task Export_LayerDefsNamingMaskedField_ReadsAsUnknownField()
        => AssertMaskedMatchesUnknownAsync(
            ExportUrl(layerDefs: BuildLayerDefs(MaskedField)),
            ExportUrl(layerDefs: BuildLayerDefs(UnknownField)));

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public Task Export_DynamicLayersDefinitionExpressionNamingMaskedField_ReadsAsUnknownField()
        => AssertMaskedMatchesUnknownAsync(
            ExportUrl(dynamicLayers: BuildDynamicLayer(MaskedField)),
            ExportUrl(dynamicLayers: BuildDynamicLayer(UnknownField)));

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public Task Export_RefusedLayer_ReturnsForbidden()
        => AssertRefusedReturnsForbiddenAsync(
            $"{ServicePath}/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=64,64&layers=show:0&f=json");

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public Task GenerateKml_LayerDefsNamingMaskedField_ReadsAsUnknownField()
        => AssertMaskedMatchesUnknownAsync(
            GenerateKmlUrl(layerDefs: BuildLayerDefs(MaskedField)),
            GenerateKmlUrl(layerDefs: BuildLayerDefs(UnknownField)));

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public Task GenerateKml_DynamicLayersDefinitionExpressionNamingMaskedField_ReadsAsUnknownField()
        => AssertMaskedMatchesUnknownAsync(
            GenerateKmlUrl(dynamicLayers: BuildDynamicLayer(MaskedField)),
            GenerateKmlUrl(dynamicLayers: BuildDynamicLayer(UnknownField)));

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public Task GenerateKml_WithoutFilter_OmitsMaskedFieldFromExtendedData()
        => WithStrictMaskedClientAsync(new FixedFieldMaskSource(MaskedField), async client =>
        {
            using var response = await client.GetAsync($"{ServicePath}/generateKml?layers=0&f=kml");
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().Contain("<Placemark>");
            body.Should().NotContain($"name=\"{MaskedField}\"");
            body.Should().NotContain("<value>sample</value>");
        });

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public Task GenerateKml_RefusedLayer_ReturnsForbidden()
        => AssertRefusedReturnsForbiddenAsync($"{ServicePath}/generateKml?layers=0&f=kml");

    [IntegrationTest]
    [Operation(Operations.Identify)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/identify")]
    public Task Identify_DynamicLayersDefinitionExpressionNamingMaskedField_ReadsAsUnknownField()
        => AssertMaskedMatchesUnknownAsync(
            IdentifyUrl(dynamicLayers: BuildDynamicLayer(MaskedField)),
            IdentifyUrl(dynamicLayers: BuildDynamicLayer(UnknownField)));

    [IntegrationTest]
    [Operation(Operations.Identify)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/identify")]
    public Task Identify_DynamicJoinKeyedOnMaskedField_ReturnsBadRequest()
        => WithStrictMaskedClientAsync(new FixedFieldMaskSource(MaskedField), async client =>
        {
            var dynamicLayers = Uri.EscapeDataString(
                """[{"id":0,"source":{"type":"dataLayer","dataSource":{"type":"joinTable","leftTableSource":{"type":"mapLayer","mapLayerId":0},"rightTableSource":{"type":"mapLayer","mapLayerId":1},"leftTableKey":"category","rightTableKey":"name","joinType":"leftOuterJoin"}}}]""");

            using var response = await client.GetAsync(IdentifyUrl(dynamicLayers));
            var body = await response.Content.ReadAsStringAsync();

            using var json = JsonDocument.Parse(body);
            json.RootElement.GetProperty("error").GetProperty("code").GetInt32()
                .Should().Be((int)HttpStatusCode.BadRequest, body);
            body.Should().Contain("unavailable key field");
        });

    [IntegrationTest]
    [Operation(Operations.Find)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/find")]
    public Task Find_DynamicLayersDefinitionExpressionNamingMaskedField_ReadsAsUnknownField()
        => AssertMaskedMatchesUnknownAsync(
            FindUrl(dynamicLayers: BuildDynamicLayer(MaskedField)),
            FindUrl(dynamicLayers: BuildDynamicLayer(UnknownField)));

    private static Task AssertMaskedMatchesUnknownAsync(string maskedUrl, string unknownUrl)
        => WithStrictMaskedClientAsync(new FixedFieldMaskSource(MaskedField), async client =>
        {
            using var masked = await client.GetAsync(maskedUrl);
            using var unknown = await client.GetAsync(unknownUrl);
            await AssertSameFieldErrorAsync(masked, unknown);
        });

    private static async Task AssertRefusedReturnsForbiddenAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        await AssertRefusedReturnsForbiddenAsync(new RefusingFieldMaskSource(), request);
    }

    private static Task AssertRefusedReturnsForbiddenAsync(RefusingFieldMaskSource masks, HttpRequestMessage request)
        => WithStrictMaskedClientAsync(masks, async client =>
        {
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            using var json = JsonDocument.Parse(body);
            json.RootElement.GetProperty("error").GetProperty("code").GetInt32()
                .Should().Be((int)HttpStatusCode.Forbidden, body);
        });

    private static async Task WithStrictMaskedClientAsync(
        IFieldMaskSource fieldMaskSource,
        Func<HttpClient, Task> action)
    {
        using var baseFactory = MapServerDynamicJoinTests.CreateFactory(
            rightLayerAnonymous: true,
            fieldMaskSource: fieldMaskSource);
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISqlFilterTranslator>();
            services.AddScoped<ISqlFilterTranslator, SchemaValidatingSqlFilterTranslator>();
            services.RemoveAll<IFeatureReader>();
            services.AddScoped<IFeatureReader>(provider => SecurityValidatingFeatureReaderProxy.Create(
                provider.GetRequiredService<TestFeatureStore>(),
                fieldMaskSource));
            services.RemoveAll<ILayerStyleCatalog>();
            services.AddSingleton(NSubstitute.Substitute.For<ILayerStyleCatalog>());
        }));
        using var client = factory.CreateClient();
        if (fieldMaskSource is RefusingFieldMaskSource refusing)
        {
            refusing.Accessor = factory.Services.GetRequiredService<IHttpContextAccessor>();
        }

        await action(client);
    }

    private static string BuildLayerDefs(string field)
        => Uri.EscapeDataString($$"""{"0":"{{field}} = 'sample'"}""");

    private static string BuildDynamicLayer(string field)
        => Uri.EscapeDataString($$"""[{"id":0,"source":{"type":"mapLayer","mapLayerId":0},"definitionExpression":"{{field}} = 'sample'"}]""");

    private static string ExportUrl(string? layerDefs = null, string? dynamicLayers = null)
        => $"{ServicePath}/export?bbox=-180,-90,180,90&bboxSR=4326&imageSR=4326&size=64,64&layers=show:0&f=json"
            + (layerDefs is not null ? $"&layerDefs={layerDefs}" : $"&dynamicLayers={dynamicLayers}");

    private static string GenerateKmlUrl(string? layerDefs = null, string? dynamicLayers = null)
        => $"{ServicePath}/generateKml?layers=0&f=kml"
            + (layerDefs is not null ? $"&layerDefs={layerDefs}" : $"&dynamicLayers={dynamicLayers}");

    private static string IdentifyUrl(string dynamicLayers)
        => $"{ServicePath}/identify?geometry=-122.5,37.5&geometryType=esriGeometryPoint"
            + "&mapExtent=-180,-90,180,90&imageDisplay=800,600,96&tolerance=10&layers=all:0"
            + $"&dynamicLayers={dynamicLayers}&f=json";

    private static string FindUrl(string dynamicLayers)
        => $"{ServicePath}/find?searchText=Feature&searchFields=name&layers=0&dynamicLayers={dynamicLayers}&f=json";

    private static async Task AssertSameFieldErrorAsync(HttpResponseMessage masked, HttpResponseMessage unknown)
    {
        var maskedBody = await masked.Content.ReadAsStringAsync();
        var unknownBody = await unknown.Content.ReadAsStringAsync();

        masked.StatusCode.Should().Be(unknown.StatusCode, $"masked={maskedBody} unknown={unknownBody}");
        using var maskedJson = JsonDocument.Parse(maskedBody);
        using var unknownJson = JsonDocument.Parse(unknownBody);
        var maskedError = maskedJson.RootElement.GetProperty("error");
        var unknownError = unknownJson.RootElement.GetProperty("error");

        maskedError.GetProperty("code").GetInt32().Should().Be(unknownError.GetProperty("code").GetInt32());
        maskedError.GetProperty("message").GetString()!
            .Should().Be(
                unknownError.GetProperty("message").GetString()!.Replace(UnknownField, MaskedField, StringComparison.OrdinalIgnoreCase),
                $"masked={maskedBody} unknown={unknownBody}");
        maskedError.GetProperty("details")[0].GetString()!
            .Should().Be(
                unknownError.GetProperty("details")[0].GetString()!.Replace(UnknownField, MaskedField, StringComparison.OrdinalIgnoreCase),
                $"masked={maskedBody} unknown={unknownBody}");
        maskedError.GetProperty("details")[0].GetString()!
            .Should().Contain(MaskedField, $"masked={maskedBody} unknown={unknownBody}");
    }

    private sealed class RefusingFieldMaskSource : IFieldMaskSource
    {
        internal IHttpContextAccessor? Accessor { get; set; }
        internal bool? SawSnapshot { get; private set; }
        internal bool? SawSnapshotForCopy { get; private set; }

        public Task<ImmutableArray<string>> ResolveAsync(
            MetadataV2Object resource,
            CancellationToken cancellationToken = default)
        {
            if (Accessor?.HttpContext is { } context)
            {
                SawSnapshot = ValidatedMetadataSnapshot.Find(context, resource) is not null;
                SawSnapshotForCopy = ValidatedMetadataSnapshot.Find(context, resource with { }) is not null;
            }

            throw new ResourceAccessDeniedException();
        }
    }

    private sealed class SchemaValidatingSqlFilterTranslator : ISqlFilterTranslator
    {
        public SqlFragment Translate(FilterExpression expression, MetadataV2Object schema)
        {
            var property = FindFirstProperty(expression);
            if (property is not null &&
                !schema.SchemaFields.Any(field =>
                    !field.Hidden && field.Name.Equals(property, StringComparison.OrdinalIgnoreCase)))
            {
                throw UnknownFilterFieldException.ForProperty(property);
            }

            return new SqlFragment(property is null ? "1 = 1" : $"\"{property}\" = 'sample'", Array.Empty<object?>());
        }

        private static string? FindFirstProperty(FilterExpression expression) => expression switch
        {
            PropertyReference prop => prop.PropertyName,
            BinaryExpression bin => FindFirstProperty(bin.Left) ?? FindFirstProperty(bin.Right),
            UnaryExpression unary => FindFirstProperty(unary.Operand),
            _ => null,
        };
    }

#pragma warning disable CA1852 // DispatchProxy emits a runtime subclass and requires a non-sealed proxy type.
    private class SecurityValidatingFeatureReaderProxy : DispatchProxy
#pragma warning restore CA1852
    {
        private IFeatureReader _inner = null!;
        private IFieldMaskSource _maskSource = null!;

        public static IFeatureReader Create(IFeatureReader inner, IFieldMaskSource maskSource)
        {
            var proxy = DispatchProxy.Create<IFeatureReader, SecurityValidatingFeatureReaderProxy>();
            var state = (SecurityValidatingFeatureReaderProxy)(object)proxy;
            state._inner = inner;
            state._maskSource = maskSource;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IFeatureReader.QueryAsync) && args is { Length: 3 })
            {
                return ValidateAndQueryAsync((int)args[0]!, (FeatureQuery)args[1]!, (CancellationToken)args[2]!);
            }

            return targetMethod!.Invoke(_inner, args);
        }

        private async Task<QueryResult<Feature>> ValidateAndQueryAsync(
            int layerId,
            FeatureQuery query,
            CancellationToken cancellationToken)
        {
            var masks = await _maskSource.ResolveAsync(null!, cancellationToken).ConfigureAwait(false);
            FeatureQuerySecurity.Validate(query with { EnforcedMaskedFields = masks });
            return await _inner.QueryAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        }
    }
}
