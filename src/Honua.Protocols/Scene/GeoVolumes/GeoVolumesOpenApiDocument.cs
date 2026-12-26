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
        "minx,miny,maxx,maxy or minx,miny,minz,maxx,maxy,maxz in CRS84h (or CRS84 when bbox-crs is 2D). Four numbers ignore height.";
    private const string BboxCrsDescription =
        "CRS of the bbox coordinates. Supported: CRS84 (http://www.opengis.net/def/crs/OGC/1.3/CRS84) and CRS84h (http://www.opengis.net/def/crs/OGC/0/CRS84h).";

    private readonly record struct Operation(string Id, string Summary, string? JsonSchemaRef, params string[] MediaTypes);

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
            WritePath(writer, "/", new Operation("getLandingPage", "Landing page", "#/components/schemas/landingPage", MetadataMediaTypes));
            WritePath(writer, "/openapi.json", new Operation("getApiDefinition", "API definition", null, MediaTypes.OpenApi));
            WritePath(writer, "/conformance", new Operation("getConformanceDeclaration", "Conformance declaration", "#/components/schemas/conformance", MetadataMediaTypes));
            WriteCollectionsPath(writer, maxLimit);
            WriteCollectionPath(writer);
            writer.WriteEndObject();

            WriteComponents(writer);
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
        var operation = new Operation("getCollections", "3D containers the caller can read", "#/components/schemas/collections", MetadataMediaTypes);
        WriteOperationStart(writer, "/collections", operation);
        writer.WriteStringQueryParameter("bbox", BboxDescription);
        writer.WriteStringQueryParameter("bbox-crs", BboxCrsDescription);
        writer.WriteLimitParameter(OgcOffsetPaging.ResolveDefaultLimit(maxLimit), maxLimit);
        writer.WriteOffsetParameter();
        WriteResponsesStart(writer, operation);
        WriteOperationEnd(writer);
    }

    private static void WriteCollectionPath(Utf8JsonWriter writer)
    {
        var operation = new Operation("describeCollection", "One 3D container", "#/components/schemas/collection", MetadataMediaTypes);
        WriteOperationStart(writer, "/collections/{collectionId}", operation);
        writer.WritePathParameter("collectionId");
        WriteResponsesStart(writer, operation);
        WriteSchemaResponse(writer, "401", "The scene requires authentication.", ProblemJson, "#/components/schemas/exception");
        WriteSchemaResponse(writer, "403", "The caller may not read the scene.", ProblemJson, "#/components/schemas/exception");
        WriteSchemaResponse(writer, "404", "No such 3D container.", ProblemJson, "#/components/schemas/exception");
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
        WriteSuccessResponse(writer, operation);
        WriteSchemaResponse(writer, "400", "Invalid request.", ProblemJson, "#/components/schemas/exception");
        WriteSchemaResponse(writer, "406", "None of the accepted media types is available.", ProblemJson, "#/components/schemas/exception");
    }

    private static void WriteSuccessResponse(Utf8JsonWriter writer, Operation operation)
    {
        writer.WriteStartObject("200");
        writer.WriteString("description", operation.Summary);
        writer.WriteStartObject("content");
        foreach (var mediaType in operation.MediaTypes)
        {
            writer.WriteStartObject(mediaType);
            writer.WriteStartObject("schema");
            if (string.Equals(mediaType, MediaTypes.Json, StringComparison.Ordinal) && operation.JsonSchemaRef is not null)
            {
                writer.WriteString("$ref", operation.JsonSchemaRef);
            }
            else
            {
                writer.WriteString("type", string.Equals(mediaType, MediaTypes.Html, StringComparison.Ordinal) ? "string" : "object");
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteSchemaResponse(Utf8JsonWriter writer, string status, string description, string mediaType, string schemaRef)
    {
        writer.WriteStartObject(status);
        writer.WriteString("description", description);
        writer.WriteStartObject("content");
        writer.WriteStartObject(mediaType);
        writer.WriteStartObject("schema");
        writer.WriteString("$ref", schemaRef);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteOperationEnd(Utf8JsonWriter writer)
    {
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteComponents(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("components");
        writer.WriteStartObject("schemas");
        WriteLinkSchema(writer);
        WriteLandingPageSchema(writer);
        WriteConformanceSchema(writer);
        WriteSpatialExtentSchema(writer);
        WriteExtentSchema(writer);
        WriteCollectionSchema(writer);
        WriteCollectionsSchema(writer);
        WriteExceptionSchema(writer);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteLinkSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("link");
        writer.WriteString("type", "object");
        writer.WriteStartArray("required");
        writer.WriteStringValue("href");
        writer.WriteEndArray();
        writer.WriteStartObject("properties");
        WriteStringProperty(writer, "href");
        WriteStringProperty(writer, "rel");
        WriteStringProperty(writer, "type");
        WriteStringProperty(writer, "hreflang");
        WriteStringProperty(writer, "title");
        writer.WriteStartObject("templated");
        writer.WriteString("type", "boolean");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteLandingPageSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("landingPage");
        writer.WriteString("type", "object");
        writer.WriteStartArray("required");
        writer.WriteStringValue("title");
        writer.WriteStringValue("links");
        writer.WriteEndArray();
        writer.WriteStartObject("properties");
        WriteStringProperty(writer, "title");
        WriteStringProperty(writer, "description");
        WriteRefArrayProperty(writer, "links", "#/components/schemas/link");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteConformanceSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("conformance");
        writer.WriteString("type", "object");
        writer.WriteStartArray("required");
        writer.WriteStringValue("conformsTo");
        writer.WriteEndArray();
        writer.WriteStartObject("properties");
        WriteStringArrayProperty(writer, "conformsTo");
        WriteRefArrayProperty(writer, "links", "#/components/schemas/link");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteSpatialExtentSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("spatialExtent");
        writer.WriteString("type", "object");
        writer.WriteStartArray("required");
        writer.WriteStringValue("bbox");
        writer.WriteEndArray();
        writer.WriteStartObject("properties");
        writer.WriteStartObject("bbox");
        writer.WriteString("type", "array");
        writer.WriteStartObject("items");
        writer.WriteString("type", "array");
        writer.WriteNumber("minItems", 4);
        writer.WriteNumber("maxItems", 6);
        writer.WriteStartObject("items");
        writer.WriteString("type", "number");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        WriteStringProperty(writer, "crs");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteExtentSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("extent");
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        writer.WriteStartObject("spatial");
        writer.WriteString("$ref", "#/components/schemas/spatialExtent");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteCollectionSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("collection");
        writer.WriteString("type", "object");
        writer.WriteStartArray("required");
        foreach (var field in new[] { "id", "title", "collectionType", "extent", "crs", "links" })
        {
            writer.WriteStringValue(field);
        }
        writer.WriteEndArray();
        writer.WriteStartObject("properties");
        WriteStringProperty(writer, "id");
        WriteStringProperty(writer, "title");
        WriteStringProperty(writer, "description");
        writer.WriteStartObject("collectionType");
        writer.WriteString("type", "string");
        writer.WriteStartArray("enum");
        writer.WriteStringValue("3d-container");
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteStartObject("extent");
        writer.WriteString("$ref", "#/components/schemas/extent");
        writer.WriteEndObject();
        WriteStringArrayProperty(writer, "crs");
        WriteRefArrayProperty(writer, "links", "#/components/schemas/link");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteCollectionsSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("collections");
        writer.WriteString("type", "object");
        writer.WriteStartArray("required");
        foreach (var field in new[] { "collections", "links", "numberMatched", "numberReturned" })
        {
            writer.WriteStringValue(field);
        }
        writer.WriteEndArray();
        writer.WriteStartObject("properties");
        WriteRefArrayProperty(writer, "collections", "#/components/schemas/collection");
        WriteRefArrayProperty(writer, "links", "#/components/schemas/link");
        WriteIntegerProperty(writer, "numberMatched");
        WriteIntegerProperty(writer, "numberReturned");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteExceptionSchema(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("exception");
        writer.WriteString("type", "object");
        writer.WriteStartObject("properties");
        WriteStringProperty(writer, "type");
        WriteStringProperty(writer, "title");
        WriteIntegerProperty(writer, "status");
        WriteStringProperty(writer, "detail");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteStringProperty(Utf8JsonWriter writer, string name)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", "string");
        writer.WriteEndObject();
    }

    private static void WriteIntegerProperty(Utf8JsonWriter writer, string name)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", "integer");
        writer.WriteEndObject();
    }

    private static void WriteStringArrayProperty(Utf8JsonWriter writer, string name)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", "array");
        writer.WriteStartObject("items");
        writer.WriteString("type", "string");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteRefArrayProperty(Utf8JsonWriter writer, string name, string schemaRef)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", "array");
        writer.WriteStartObject("items");
        writer.WriteString("$ref", schemaRef);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
