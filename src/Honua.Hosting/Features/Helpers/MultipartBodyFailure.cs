// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Helpers;

// Kestrel and the multipart readers report an empty, truncated or boundary-mismatched body as an
// IOException (BadHttpRequestException included) or InvalidDataException. Both are caller mistakes.
internal static class MultipartBodyFailure
{
    public const string IncompleteBodyMessage = "The request body is not complete multipart form data.";
    public const string OversizedBodyMessage = "The request body is larger than this route accepts.";

    public static bool IsMalformedBody(Exception exception)
        => exception is IOException or InvalidDataException;

    public static int StatusCodeFor(Exception exception)
        => IsOversized(exception) ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest;

    public static string MessageFor(Exception exception)
        => IsOversized(exception) ? OversizedBodyMessage : IncompleteBodyMessage;

    private static bool IsOversized(Exception exception)
        => exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge };
}
