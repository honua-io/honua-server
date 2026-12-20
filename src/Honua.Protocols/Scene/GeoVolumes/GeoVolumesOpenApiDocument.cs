// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Scene.GeoVolumes;

internal static class GeoVolumesOpenApiDocument
{
    internal const string Title = "Honua OGC API 3D GeoVolumes (experimental)";
    internal const string Description =
        "Experimental, read-only discovery of published 3D scenes. Follows the OGC 22-029 Candidate SWG Draft, "
        + "which is not an OGC Standard and can change.";

    private const string ProblemJson = "application/problem+json";
    private const string BboxDescription =
        "minx,miny,maxx,maxy or minx,miny,minz,maxx,maxy,maxz in CRS84h. Four numbers ignore height.";

    private readonly record struct Operation(string Id, string Summary, params string[] MediaTypes);

    private static readonly string[] MetadataMediaTypes = [MediaTypes.Json, MediaTypes.Html];

    internal static string Build(string serverUrl, int maxLimit)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("openapi", "3.0.3");
            WriteInfo(writer, serverUrl);

            writer.WriteStartObject("paths");
            WritePath(writer, "/", new Operation("getLandingPage", "Landing page", MetadataMediaTypes));
            WritePath(writer, "/openapi.json", new Operation("getApiDefinition", "API definition", MediaTypes.OpenApi));
            WritePath(writer, "/conformance", new Operation("getConformanceDeclaration", "Conformance declaration", MetadataMediaTypes));
            WriteCollectionsPath(writer, maxLimit);
            WriteCollectionPath(writer);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteInfo(Utf8JsonWriter writer, string serverUrl)
    {
        writer.WriteStartObject("info");
        writer.WriteString("title", Title);
        writer.WriteString("description", Description);
        writer.WriteString("version", "1.0.0-draft");
        writer.WriteEndObject();

        writer.WriteStartArray("servers");
        writer.WriteStartObject();
        writer.WriteString("url", serverUrl);
        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    private static void WritePath(Utf8JsonWriter writer, string path, Operation operation)
    {
        WriteOperationStart(writer, path, operation);
        WriteResponsesStart(writer, operation);
        WriteOperationEnd(writer);
    }

    private static void WriteCollectionsPath(Utf8JsonWriter writer, int maxLimit)
    {
        var operation = new Operation("getCollections", "3D containers the caller can read", MetadataMediaTypes);
        WriteOperationStart(writer, "/collections", operation);
        writer.WriteStringQueryParameter("bbox", BboxDescription);
        writer.WriteLimitParameter(OgcOffsetPaging.ResolveDefaultLimit(maxLimit), maxLimit);
        writer.WriteOffsetParameter();
        WriteResponsesStart(writer, operation);
        WriteOperationEnd(writer);
    }

    private static void WriteCollectionPath(Utf8JsonWriter writer)
    {
        var operation = new Operation("describeCollection", "One 3D container", MetadataMediaTypes);
        WriteOperationStart(writer, "/collections/{collectionId}", operation);
        writer.WritePathParameter("collectionId");
        writer.WriteStringQueryParameter("bbox", BboxDescription);
        WriteResponsesStart(writer, operation);
        writer.WriteResponse("401", "The scene requires authentication.", ProblemJson);
        writer.WriteResponse("403", "The caller may not read the scene.", ProblemJson);
        writer.WriteResponse("404", "No such 3D container.", ProblemJson);
        WriteOperationEnd(writer);
    }

    private static void WriteOperationStart(Utf8JsonWriter writer, string path, Operation operation)
    {
        writer.WriteStartObject(path);
        writer.WriteStartObject("get");
        writer.WriteString("operationId", operation.Id);
        writer.WriteString("summary", operation.Summary);
        writer.WriteStartArray("parameters");
        writer.WriteStringQueryParameter("f", "Response format.");
    }

    private static void WriteResponsesStart(Utf8JsonWriter writer, Operation operation)
    {
        writer.WriteEndArray();
        writer.WriteStartObject("responses");
        writer.WriteResponse("200", operation.Summary, operation.MediaTypes);
        writer.WriteResponse("400", "Invalid request.", ProblemJson);
        if (operation.MediaTypes.Length > 1)
        {
            writer.WriteResponse("406", "None of the accepted media types is available.", ProblemJson);
        }
    }

    private static void WriteOperationEnd(Utf8JsonWriter writer)
    {
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
