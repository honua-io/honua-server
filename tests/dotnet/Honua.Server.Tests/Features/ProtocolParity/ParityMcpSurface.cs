// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.MapTools;

namespace Honua.Server.Tests.Features.ProtocolParity;

// The MCP feature query tool. An agent asks for full precision so its coordinates are comparable.
public sealed class McpQuerySurface : IParitySurface
{
    private const int FullPrecision = -1;
    private const int JsonRpcInvalidParams = -32602;
    private const int BadRequest = 400;
    private const int InternalError = 500;

    public string Name => "mcp";

    public bool Serves(ParityQuery query) => true;

    public async Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query)
    {
        var arguments = Arguments(layer, query);
        using var response = await fixture.McpClient.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = QueryFeaturesTool.ToolName, arguments },
        });
        var body = await response.Content.ReadAsStringAsync();
        var correlationId = response.Headers.TryGetValues(ParityHttp.CorrelationHeader, out var values) ? values.FirstOrDefault() : null;
        var description = $"POST /mcp {QueryFeaturesTool.ToolName} {JsonSerializer.Serialize(arguments)}";
        var http = new ParityHttpResponse(description, (int)response.StatusCode, body) { CorrelationId = correlationId };
        if (http.Status >= 400)
        {
            return ParityHttp.Refused(http, http.Status);
        }

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            var invalidParams = error.TryGetProperty("code", out var code) && code.GetInt32() == JsonRpcInvalidParams;
            return ParityHttp.Refused(http, invalidParams ? BadRequest : InternalError);
        }

        var result = root.GetProperty("result");
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
        {
            return ParityHttp.Refused(http, NamesLimit(result) ? BadRequest : InternalError);
        }

        var features = result.GetProperty("structuredContent").GetProperty("features").EnumerateArray()
            .Select(feature => ParityGeoJson.Feature(layer.Layer, feature, new(ParityNormalizer.Wgs84, IdPrefix: null)))
            .ToArray();
        return ParityOutcome.Answered(description, body, features);
    }

    // MCP names no resource in its URL; an unknown layer is a tool error inside a JSON-RPC answer.
    public bool Raises(ParityError error) => error != ParityError.UnknownResource;

    public async Task<ParityErrorAnswer> ProvokeAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityError error)
    {
        if (error == ParityError.MalformedParameter)
        {
            // Clients of the current protocol version get an HTTP 400 for a body that is not JSON.
            using var malformed = new StringContent("{\"jsonrpc\":\"2.0\",", System.Text.Encoding.UTF8, "application/json");
            malformed.Headers.Add(McpModernProtocol.VersionHeader, McpModernProtocol.Version);
            return ParityErrorAnswer.From(await ParityHttp.SendAsync(fixture.McpClient, new ParityRequest(HttpMethod.Post, "/mcp") { Content = malformed }));
        }

        var request = error switch
        {
            ParityError.MethodNotAllowed => new ParityRequest(HttpMethod.Put, "/mcp"),
            ParityError.PayloadTooLarge => new(HttpMethod.Post, "/mcp"),
            _ => throw new ArgumentOutOfRangeException(nameof(error), error, null),
        };
        return await ParityErrors.SendAsync(fixture.McpClient, error, request);
    }

    private static Dictionary<string, object> Arguments(PublishedParityLayer layer, ParityQuery query)
    {
        var arguments = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["serviceId"] = layer.ServiceName,
            ["serviceLayerIndex"] = layer.ServiceLayerIndex,
            ["geometryPrecision"] = FullPrecision,
        };
        switch (query)
        {
            case ParityQuery.SubsetBbox:
                arguments["bbox"] = Corners(layer.Layer.SubsetBbox);
                break;
            case ParityQuery.WorldBbox:
                arguments["bbox"] = Corners(ParityBbox.World);
                break;
            case ParityQuery.AttributeFilter:
                arguments["where"] = OgcFeaturesSurface.PopulationAboveThreshold;
                break;
            case ParityQuery.SingleId:
                arguments["where"] = $"{ParityLayer.IdField} = {ParityLayer.SingleFeatureId}";
                break;
            case ParityQuery.PageBeyondEnd:
                arguments["limit"] = ParityQueries.PageSize;
                arguments["resultOffset"] = ParityQueries.PageBeyondEndOffset;
                break;
            case ParityQuery.InvalidLimit:
                arguments["limit"] = ParityQueries.MalformedLimit;
                break;
        }

        return arguments;
    }

    // A tool error counts as the parameter refusal only when it names the malformed argument.
    private static bool NamesLimit(JsonElement result)
        => result.GetRawText().Contains("limit", StringComparison.OrdinalIgnoreCase);

    private static double[] Corners(ParityBbox bbox) => [bbox.Min.X, bbox.Min.Y, bbox.Max.X, bbox.Max.Y];
}
