// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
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

public sealed record ParityErrorRequest(HttpMethod Method, string Path);

public sealed record ParityErrorAnswer(string Request, int Status, string MediaType, string Body)
{
    public required bool IsStructured { get; init; }

    public static ParityErrorAnswer From(ParityHttpResponse response)
        => new(response.Request, response.Status, response.MediaType, response.Body) { IsStructured = ParityHttp.IsStructured(response.Body) };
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

    public static async Task<ParityErrorAnswer> SendAsync(HttpClient client, ParityError error, ParityErrorRequest request)
    {
        using var content = error == ParityError.PayloadTooLarge ? OversizedBody() : null;
        var description = $"{request.Method} {request.Path}";
        var response = await ParityHttp.SendAsync(client, request.Method, request.Path, content);
        return ParityErrorAnswer.From(response with { Request = description });
    }

    private static ByteArrayContent OversizedBody()
    {
        var content = new ByteArrayContent(new byte[_oversizedBodyLength]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }
}
