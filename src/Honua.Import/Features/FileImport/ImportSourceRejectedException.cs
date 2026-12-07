// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Import.FileImport;

// A staging rejection whose message is written for the caller and is returned verbatim.
internal sealed class ImportSourceRejectedException(string message, int statusCode = StatusCodes.Status400BadRequest)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public static ImportSourceRejectedException TooLarge(string message)
        => new(message, StatusCodes.Status413PayloadTooLarge);
}
