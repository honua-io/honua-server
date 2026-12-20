// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

internal sealed record ProbeHttpResponse(string Protocol, int Status, string Body);

internal sealed class ReadParityProbeClient(ProtocolParityFixture fixture)
{
    public async Task<ProbeHttpResponse> GetFeatureServerAsync(ReadProbeLayer layer, string queryString)
        => await GetAsync(
            "featureserver",
            $"/rest/services/{layer.ServiceName}/FeatureServer/{layer.ServiceLayerIndex}/query?{queryString}");

    public async Task<ProbeHttpResponse> GetOgcAsync(ReadProbeLayer layer, string queryString)
        => await GetAsync(
            "ogc-features",
            $"/ogc/features/collections/{layer.StorageLayerId}/items?{queryString}");

    public async Task<ProbeHttpResponse> GetOgcItemAsync(ReadProbeLayer layer, long id)
        => await GetAsync(
            "ogc-features-item",
            $"/ogc/features/collections/{layer.StorageLayerId}/items/{id}");

    public async Task<ProbeHttpResponse> GetWfsAsync(ReadProbeLayer layer, string queryString)
        => await GetAsync(
            "wfs",
            $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES={Uri.EscapeDataString(layer.WfsTypeName)}&{queryString}");

    public async Task<ProbeHttpResponse> GetWfsPropertyValueAsync(ReadProbeLayer layer, string valueReference)
        => await GetAsync(
            "wfs-propval",
            $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetPropertyValue&TYPENAMES={Uri.EscapeDataString(layer.WfsTypeName)}&VALUEREFERENCE={Uri.EscapeDataString(valueReference)}");

    public async Task<ProbeHttpResponse> PostWfsXmlAsync(string xml)
    {
        using var content = new StringContent(xml, Encoding.UTF8, "application/xml");
        using var resp = await fixture.Client.PostAsync("/wfs", content);
        return new ProbeHttpResponse("wfs-xml", (int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    public async Task<ProbeHttpResponse> GetODataAsync(ReadProbeLayer layer, string queryString)
        => await GetAsync(
            "odata",
            $"/odata/Layers({layer.StorageLayerId})/Features?{queryString}");

    public async Task<ProbeHttpResponse> GetODataItemAsync(ReadProbeLayer layer, long id)
        => await GetAsync(
            "odata-item",
            $"/odata/Layers({layer.StorageLayerId})/Features({id})");

    public async Task<ProbeHttpResponse> QueryGrpcAsync(Proto.QueryFeaturesRequest request)
    {
        using var channel = CreateGrpcChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        try
        {
            var resp = await client.QueryFeaturesAsync(request, GrpcHeaders());
            return new ProbeHttpResponse("grpc", 200, resp.ToString());
        }
        catch (RpcException ex)
        {
            return new ProbeHttpResponse("grpc", MapGrpcStatus(ex.StatusCode), $"{ex.StatusCode}: {ex.Status.Detail}");
        }
    }

    public async Task<(int Status, Proto.QueryFeaturesResponse? Response, string Error)> QueryGrpcTypedAsync(
        Proto.QueryFeaturesRequest request)
    {
        using var channel = CreateGrpcChannel();
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        try
        {
            var resp = await client.QueryFeaturesAsync(request, GrpcHeaders());
            return (200, resp, string.Empty);
        }
        catch (RpcException ex)
        {
            return (MapGrpcStatus(ex.StatusCode), null, $"{ex.StatusCode}: {ex.Status.Detail}");
        }
    }

    public static Proto.QueryFeaturesRequest GrpcBase(ReadProbeLayer layer) => new()
    {
        ServiceId = layer.ServiceName,
        LayerId = layer.ServiceLayerIndex,
        ReturnGeometry = true,
    };

    public static void AssertNoInternalLeak(ProbeHttpResponse response, string tableName)
    {
        var forbidden = new[]
        {
            "SELECT ",
            "FROM public.",
            "pg_catalog",
            "Npgsql",
            "PostgresException",
            "System.",
            "at Honua.",
            tableName,
        };
        foreach (var token in forbidden)
        {
            if (response.Body.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"{response.Protocol} (HTTP {response.Status}) leaked '{token}': {Truncate(response.Body)}");
            }
        }
    }

    private async Task<ProbeHttpResponse> GetAsync(string protocol, string url)
    {
        using var resp = await fixture.Client.GetAsync(url);
        return new ProbeHttpResponse(protocol, (int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private GrpcChannel CreateGrpcChannel()
        => GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.Host.CreateHandler()),
        });

    private Metadata GrpcHeaders()
    {
        var headers = new Metadata { { "X-API-Key", WebAppFixture.SharedAdminPassword } };
        if (fixture.Host.CurrentSchema is not null)
        {
            headers.Add("X-Honua-Test-Schema", fixture.Host.CurrentSchema);
        }

        return headers;
    }

    private static int MapGrpcStatus(StatusCode code) => code switch
    {
        StatusCode.InvalidArgument => (int)HttpStatusCode.BadRequest,
        StatusCode.NotFound => (int)HttpStatusCode.NotFound,
        StatusCode.PermissionDenied => (int)HttpStatusCode.Forbidden,
        StatusCode.Unauthenticated => (int)HttpStatusCode.Unauthorized,
        StatusCode.ResourceExhausted => (int)HttpStatusCode.TooManyRequests,
        StatusCode.OutOfRange => (int)HttpStatusCode.BadRequest,
        StatusCode.FailedPrecondition => (int)HttpStatusCode.PreconditionFailed,
        StatusCode.Unimplemented => (int)HttpStatusCode.NotImplemented,
        _ => (int)HttpStatusCode.InternalServerError,
    };

    private static string Truncate(string text) => text.Length <= 400 ? text : text[..400] + "...";
}
