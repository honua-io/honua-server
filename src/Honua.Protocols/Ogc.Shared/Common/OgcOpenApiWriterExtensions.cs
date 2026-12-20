// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Protocols.Ogc.Common;

internal static class OgcOpenApiWriterExtensions
{
    internal static void WritePathParameter(this Utf8JsonWriter writer, string name)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("in", "path");
        writer.WriteBoolean("required", true);
        writer.WriteStartObject("schema");
        writer.WriteString("type", "string");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    internal static void WriteStringQueryParameter(this Utf8JsonWriter writer, string name, string description)
    {
        writer.WriteQueryParameterStart(name, description);
        writer.WriteString("type", "string");
        writer.WriteQueryParameterEnd();
    }

    internal static void WriteLimitParameter(this Utf8JsonWriter writer, int defaultLimit, int maxLimit)
    {
        writer.WriteQueryParameterStart(
            "limit", $"Maximum number of results per page. A value above {maxLimit} is served as {maxLimit}.");
        writer.WriteString("type", "integer");
        writer.WriteNumber("minimum", 1);
        writer.WriteNumber("maximum", maxLimit);
        writer.WriteNumber("default", defaultLimit);
        writer.WriteQueryParameterEnd();
    }

    internal static void WriteOffsetParameter(this Utf8JsonWriter writer)
    {
        writer.WriteQueryParameterStart("offset", "Number of matching results to skip.");
        writer.WriteString("type", "integer");
        writer.WriteNumber("minimum", 0);
        writer.WriteNumber("default", 0);
        writer.WriteQueryParameterEnd();
    }

    internal static void WriteResponse(
        this Utf8JsonWriter writer, string status, string description, params string[] mediaTypes)
    {
        writer.WriteStartObject(status);
        writer.WriteString("description", description);
        writer.WriteStartObject("content");
        foreach (var mediaType in mediaTypes)
        {
            writer.WriteStartObject(mediaType);
            writer.WriteStartObject("schema");
            writer.WriteString("type", mediaType.EndsWith("+xml", StringComparison.Ordinal) ? "string" : "object");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteQueryParameterStart(this Utf8JsonWriter writer, string name, string description)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("in", "query");
        writer.WriteString("description", description);
        writer.WriteBoolean("required", false);
        writer.WriteStartObject("schema");
    }

    private static void WriteQueryParameterEnd(this Utf8JsonWriter writer)
    {
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
