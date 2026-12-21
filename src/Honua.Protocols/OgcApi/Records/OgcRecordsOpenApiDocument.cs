// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Records;

internal static class OgcRecordsOpenApiDocument
{
    private const string GeoJson = "application/geo+json";
    private const string Json = "application/json";
    private const string ProblemJson = "application/problem+json";

    public static string Build(string baseUrl, int defaultLimit, int maxLimit)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("openapi", "3.0.3");

            writer.WriteStartObject("info");
            writer.WriteString("title", "Honua OGC API Records");
            writer.WriteString("description", "Read-only metadata record discovery for Honua catalog services and layers.");
            writer.WriteString("version", "1.0.0");
            writer.WriteEndObject();

            writer.WriteStartArray("servers");
            writer.WriteStartObject();
            writer.WriteString("url", $"{baseUrl}/ogc/records");
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartObject("paths");
            WriteMetadataPath(writer, "/", "getLandingPage", "Landing page", Json, hasCollectionId: false);
            WriteMetadataPath(writer, "/openapi.json", "getApiDefinition", "API definition", "application/vnd.oai.openapi+json;version=3.0", hasCollectionId: false);
            WriteMetadataPath(writer, "/conformance", "getConformanceDeclaration", "Conformance declaration", Json, hasCollectionId: false);
            WriteMetadataPath(writer, "/collections", "getCollections", "Record collections", Json, hasCollectionId: false);
            WriteMetadataPath(writer, "/collections/{collectionId}", "describeCollection", "Record collection metadata", Json, hasCollectionId: true);
            WriteItemsPath(writer, defaultLimit, maxLimit);
            WriteItemPath(writer);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteMetadataPath(Utf8JsonWriter writer, string path, string operationId, string summary, string mediaType, bool hasCollectionId)
    {
        writer.WriteStartObject(path);
        writer.WriteStartObject("get");
        writer.WriteString("operationId", operationId);
        writer.WriteString("summary", summary);
        writer.WriteStartArray("parameters");
        if (hasCollectionId)
        {
            writer.WritePathParameter("collectionId");
        }

        writer.WriteStringQueryParameter("f", "Response format.");
        writer.WriteEndArray();
        writer.WriteStartObject("responses");
        writer.WriteResponse("200", summary, mediaType);
        writer.WriteResponse("400", "Invalid request.", ProblemJson);
        if (hasCollectionId)
        {
            writer.WriteResponse("404", "Record collection not found.", ProblemJson);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteItemsPath(Utf8JsonWriter writer, int defaultLimit, int maxLimit)
    {
        writer.WriteStartObject("/collections/{collectionId}/items");
        writer.WriteStartObject("get");
        writer.WriteString("operationId", "getRecords");
        writer.WriteString("summary", "Search records");
        writer.WriteStartArray("parameters");
        writer.WritePathParameter("collectionId");
        writer.WriteStringQueryParameter("f", "Response format (json or geojson).");

        writer.WriteLimitParameter(defaultLimit, maxLimit);
        writer.WriteOffsetParameter();
        writer.WriteStringQueryParameter("bbox", "minx,miny,maxx,maxy or minx,miny,minz,maxx,maxy,maxz.");
        writer.WriteStringQueryParameter("datetime", "RFC 3339 instant or interval.");
        writer.WriteStringQueryParameter("q", "Comma-separated free-text search terms (OR).");
        writer.WriteStringQueryParameter("ids", "Comma-separated record ids.");
        writer.WriteStringQueryParameter("type", "Comma-separated record types (service, dataset).");
        writer.WriteStringQueryParameter("externalIds", "Comma-separated external identifiers.");
        writer.WriteEndArray();

        writer.WriteStartObject("responses");
        writer.WriteResponse("200", "Records matching the query.", GeoJson);
        writer.WriteResponse("400", "Invalid query parameter.", ProblemJson);
        writer.WriteResponse("404", "Record collection not found.", ProblemJson);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteItemPath(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("/collections/{collectionId}/items/{recordId}");
        writer.WriteStartObject("get");
        writer.WriteString("operationId", "getRecord");
        writer.WriteString("summary", "Get a record");
        writer.WriteStartArray("parameters");
        writer.WritePathParameter("collectionId");
        writer.WritePathParameter("recordId");
        writer.WriteStringQueryParameter("f", "Response format: json, geojson, iso19139, iso19115-3 or dcat (DCAT-AP JSON-LD).");
        writer.WriteEndArray();
        writer.WriteStartObject("responses");
        writer.WriteResponse("200", "The record, as GeoJSON or in a negotiated metadata encoding.",
            GeoJson, OgcRecordMetadataFormats.Iso19139MediaType, OgcRecordMetadataFormats.Iso19115Part3MediaType,
            OgcRecordMetadataFormats.DcatMediaType);
        writer.WriteResponse("400", "Invalid request.", ProblemJson);
        writer.WriteResponse("404", "Record collection or record not found.", ProblemJson);
        writer.WriteResponse("406", "None of the accepted media types is available.", ProblemJson);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
