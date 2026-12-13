// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml.Linq;
using Honua.Core.Configuration;

namespace Honua.Server.Tests.Features.ProtocolParity;

// The client errors every protocol surface must report in an error document its clients can read.
public enum ParityError
{
    MalformedParameter = 400,
    UnknownResource = 404,
    MethodNotAllowed = 405,
    PayloadTooLarge = 413,
}

public sealed record ParityRequest(HttpMethod Method, string Path)
{
    public HttpContent? Content { get; init; }
}

public sealed record ParityErrorAnswer(string Request, int Status)
{
    public required string MediaType { get; init; }

    public required string Body { get; init; }

    public required bool IsErrorDocument { get; init; }

    public static ParityErrorAnswer From(ParityHttpResponse response) => new(response.Request, response.Status)
    {
        MediaType = response.MediaType,
        Body = response.Body,
        IsErrorDocument = ParityErrors.IsErrorDocument(response.Body),
    };
}

public static class ParityErrors
{
    public const string UnknownSegment = "nope";
    public const int UnknownServiceLayerIndex = 999;
    public const long UnknownFeatureId = 999_999;

    public static readonly IReadOnlyList<ParityError> All = Enum.GetValues<ParityError>();

    public static readonly IReadOnlySet<string> ErrorMediaTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "application/problem+json",
        "application/json",
        "application/xml",
        "text/xml",
        "application/grpc",
    };

    // One byte past the edit payload ceiling, the largest body any protocol surface accepts.
    private static readonly long _oversizedBodyLength = new LimitsOptions().Edits.MaxPayloadSize + 1;

    // Members that name an error in the envelopes the protocols write: problem details (title, detail),
    // the OData and GeoServices error object (error), the JSON-RPC error and plain message bodies.
    private static readonly string[] _errorMembers = ["error", "errors", "title", "detail", "message"];

    // An error document, not any JSON object or XML: a JSON object with an error member, or an OWS or
    // WFS exception report.
    public static bool IsErrorDocument(string body)
    {
        var trimmed = body.TrimStart();
        try
        {
            if (trimmed.StartsWith('{'))
            {
                using var document = JsonDocument.Parse(trimmed);
                return _errorMembers.Any(member => document.RootElement.TryGetProperty(member, out var value)
                    && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined));
            }

            return trimmed.StartsWith('<')
                && XDocument.Parse(trimmed).Root is { } root
                && root.Name.LocalName.Contains("Exception", StringComparison.Ordinal)
                && root.Descendants().Any();
        }
        catch (Exception exception) when (exception is JsonException or System.Xml.XmlException)
        {
            return false;
        }
    }

    public static async Task<ParityErrorAnswer> SendAsync(HttpClient client, ParityError error, ParityRequest request)
    {
        using var content = error == ParityError.PayloadTooLarge ? OversizedBody() : null;
        var description = $"{request.Method} {request.Path}";
        var response = await ParityHttp.SendAsync(client, request with { Content = content });
        return ParityErrorAnswer.From(response with { Request = description });
    }

    private static ByteArrayContent OversizedBody()
    {
        var content = new ByteArrayContent(new byte[_oversizedBodyLength]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }
}
