// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Helpers;

namespace Honua.Server.Features.Admin;

// Xml is null when the request body is longer than MaxBytes.
internal sealed record SldImportBody(string? Xml)
{
    internal const int MaxBytes = 1_048_576;

    public static async ValueTask<SldImportBody?> BindAsync(HttpContext context)
        => new(await BoundedRequestBodyReader.ReadTextAsync(context.Request, MaxBytes, context.RequestAborted).ConfigureAwait(false));

    // Reading the request body drops the mark.
    internal static string WithoutByteOrderMark(string text) => text.StartsWith('\uFEFF') ? text[1..] : text;
}
