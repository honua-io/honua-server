// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Helpers;

// Kestrel and the multipart readers report an empty, truncated or boundary-mismatched body as an
// IOException (BadHttpRequestException included) or InvalidDataException. Both are caller mistakes,
// except an IOException from a full staging disk.
internal static class MultipartBodyFailure
{
    public const string IncompleteBodyMessage = "The request body is not complete multipart form data.";
    public const string OversizedBodyMessage = "The request body is larger than this route accepts.";
    public const string InvalidBoundaryMessage = "Multipart request is missing a valid boundary (at most 70 characters).";

    // RFC 2046 caps a boundary at 70 characters; MultipartReader throws on a longer one.
    private const int MaxBoundaryLength = 70;

    // Linux ENOSPC and EDQUOT surface as the raw errno; Windows reports ERROR_DISK_FULL and ERROR_HANDLE_DISK_FULL.
    private static readonly int[] StorageFullCodes = [28, 122, unchecked((int)0x80070070), unchecked((int)0x80070027)];

    public static bool IsUsableBoundary([NotNullWhen(true)] string? boundary)
        => !string.IsNullOrWhiteSpace(boundary) && boundary.Length <= MaxBoundaryLength;

    public static bool IsMalformedBody(Exception exception)
        => exception is InvalidDataException
            || (exception is IOException && !StorageFullCodes.Contains(exception.HResult));

    public static bool IsOversized(Exception exception)
        => exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge };

    public static int StatusCodeFor(Exception exception)
        => IsOversized(exception) ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest;

    public static string MessageFor(Exception exception)
        => IsOversized(exception) ? OversizedBodyMessage : IncompleteBodyMessage;
}
