// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Caching;

internal static class IndentedJson
{
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = true };

    // f=pjson is the GeoServices REST request for the same JSON document, indented for reading.
    internal static bool IsRequested(IQueryCollection query)
        => query.TryGetValue("f", out var format)
           && string.Equals(format.ToString().Trim(), "pjson", StringComparison.OrdinalIgnoreCase);

    internal static byte[] Serialize<T>(T payload, JsonTypeInfo<T> typeInfo)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            JsonSerializer.Serialize(writer, payload, typeInfo);
        }

        return stream.ToArray();
    }
}
