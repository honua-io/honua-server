// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;

namespace Honua.Ai.Protocols.Mcp.Tools;

// Only these fields are projected, so later REST credential metadata cannot leak onto the MCP wire.
internal static class McpConnectionDiscoveryProjection
{
    internal const string ConnectionsOperationId = "admin.connections.list";
    internal const string TablesOperationId = "admin.connections.tables.discover";
    internal const string LayersOperationId = "admin.connections.layers.list";

    private static readonly JsonElement ConnectionsOutputSchema = Parse("""
        {
          "type": "object",
          "required": [
            "data"
          ],
          "properties": {
            "data": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": [
                  "id",
                  "name",
                  "provider",
                  "isActive",
                  "status"
                ],
                "properties": {
                  "id": {
                    "type": "string"
                  },
                  "name": {
                    "type": "string"
                  },
                  "provider": {
                    "type": "string"
                  },
                  "isActive": {
                    "type": "boolean"
                  },
                  "status": {
                    "type": "string"
                  }
                }
              }
            }
          }
        }
        """);
    private static readonly JsonElement TablesOutputSchema = Parse("""
        {
          "type": "object",
          "required": [
            "tables",
            "hiddenSchemas"
          ],
          "properties": {
            "tables": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": [
                  "schema",
                  "table",
                  "geometryColumn",
                  "geometryType",
                  "estimatedRows"
                ],
                "properties": {
                  "schema": {
                    "type": "string"
                  },
                  "table": {
                    "type": "string"
                  },
                  "geometryColumn": {
                    "type": [
                      "string",
                      "null"
                    ]
                  },
                  "geometryType": {
                    "type": [
                      "string",
                      "null"
                    ]
                  },
                  "estimatedRows": {
                    "type": [
                      "integer",
                      "null"
                    ]
                  }
                }
              }
            },
            "hiddenSchemas": {
              "type": "array",
              "items": {
                "type": "string"
              }
            },
            "hiddenSchemasReason": {
              "type": [
                "string",
                "null"
              ]
            }
          }
        }
        """);

    internal static bool Contains(string operationId) =>
        operationId is ConnectionsOperationId or TablesOperationId or LayersOperationId;

    internal static string InputName(string operationId, string parameterName) =>
        (operationId is TablesOperationId or LayersOperationId) && parameterName == "id" ? "connectionId" : parameterName;

    internal static McpToolDescriptor Describe(string operationId, string name, JsonElement inputSchema)
    {
        if (operationId == LayersOperationId) return McpPublishedLayerDiscovery.Describe(name, inputSchema);
        var connections = operationId == ConnectionsOperationId;
        var title = connections ? "List connections" : "List connection tables";
        return new McpToolDescriptor
        {
            Name = name,
            Title = title,
            Description = connections
                ? "List database connections: id, name, provider, isActive, and health status. Admin read permission required. No credentials or connection strings. Use an id with honua_admin_connection_tables_list."
                : "List spatial tables in connectionId: schema, table, geometryColumn, geometryType (geometry family), and estimatedRows, plus hiddenSchemas and hiddenSchemasReason for spatial schemas omitted from discovery. Admin read permission required. Use these fields with honua_admin_layer_publish.",
            InputSchema = inputSchema,
            OutputSchema = connections ? ConnectionsOutputSchema : TablesOutputSchema,
            Annotations = McpToolAnnotationSets.ReadOnly(title),
        };
    }

    internal static McpToolsCallResult CreateResult(string operationId, OperationHandle handle)
    {
        if (handle.Status == OperationHandleStatus.Denied)
            return McpToolHelpers.ErrorResult(new GeoprocessingAuthorizationException(
                requiresAuthentication: false, message: "Connection discovery is not authorized."));

        // Never forward arbitrary error bodies, exception messages, or other operation details.
        // Only known status/title pairs map to fixed safe messages; completed reads enter the field allowlist.
        if (handle.Status != OperationHandleStatus.Completed ||
            handle.Result?.Details.TryGetValue("response", out var response) != true || response is null)
            return FailedResult(handle);

        try
        {
            return McpToolHelpers.SuccessJsonElement(ProjectResponse(operationId, response));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return FailedResult();
        }
    }

    private static McpToolsCallResult FailedResult(OperationHandle handle)
    {
        var (statusCode, title) = ReadProblemKey(handle);
        Exception error = (statusCode, title) switch
        {
            (400, "Invalid connection identifier") =>
                new GeoprocessingValidationException("Connection identifier is invalid."),
            (403, "Connection access denied") =>
                new GeoprocessingAuthorizationException(requiresAuthentication: false, message: "Connection discovery is not authorized."),
            (404, "Connection not found") =>
                new GeoprocessingNotFoundException("Connection was not found."),
            (422, "Connection cannot be used") =>
                new GeoprocessingPreconditionFailedException("Connection cannot be used."),
            (503, "Data connection inactive") =>
                new GeoprocessingPreconditionFailedException("Connection is inactive."),
            (503, "Connection credentials unavailable") =>
                new GeoprocessingPreconditionFailedException("Connection credentials are unavailable and the connection cannot be used."),
            (503, "Database Connection Unavailable") =>
                new GeoprocessingStoreUnavailableException("Connection is unreachable."),
            _ => new InvalidOperationException("Connection discovery failed.")
        };
        return McpToolHelpers.ErrorResult(error);
    }

    private static McpToolsCallResult FailedResult() =>
        McpToolHelpers.ErrorResult(new InvalidOperationException("Connection discovery failed."));

    private static (int? StatusCode, string? Title) ReadProblemKey(OperationHandle handle)
    {
        var details = handle.Result?.Details;
        if (details is null) return (null, null);

        int? statusCode = details.TryGetValue("statusCode", out var rawStatus) &&
                          int.TryParse(rawStatus, System.Globalization.NumberStyles.Integer,
                              System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
        if (!details.TryGetValue("response", out var response) || string.IsNullOrWhiteSpace(response))
            return (statusCode, null);

        try
        {
            using var document = JsonDocument.Parse(response);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (statusCode, null);
            statusCode ??= document.RootElement.TryGetProperty("status", out var statusProp) &&
                           statusProp.ValueKind == JsonValueKind.Number && statusProp.TryGetInt32(out var bodyStatus)
                ? bodyStatus
                : null;
            var title = document.RootElement.TryGetProperty("title", out var titleProp) &&
                        titleProp.ValueKind == JsonValueKind.String
                ? titleProp.GetString()
                : null;
            return (statusCode, title);
        }
        catch (JsonException)
        {
            return (statusCode, null);
        }
    }

    internal static JsonElement ProjectResponse(string operationId, string response)
    {
        using var document = JsonDocument.Parse(response);
        if (operationId == LayersOperationId) return McpPublishedLayerDiscovery.Project(document.RootElement);
        var connections = operationId == ConnectionsOperationId;
        var arrayName = connections ? "data" : "tables";
        var rows = document.RootElement.GetProperty(arrayName);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray(arrayName);
            foreach (var row in rows.EnumerateArray())
                if (connections) WriteConnectionRow(writer, row);
                else WriteTableRow(writer, row);
            writer.WriteEndArray();
            if (!connections) WriteHiddenSchemas(writer, document.RootElement);
            writer.WriteEndObject();
        }
        using var projected = JsonDocument.Parse(buffer.WrittenMemory);
        return projected.RootElement.Clone();
    }

    private static void WriteConnectionRow(Utf8JsonWriter writer, JsonElement row)
    {
        writer.WriteStartObject();
        WriteString(writer, row, "connectionId", "id");
        WriteString(writer, row, "name", "name");
        WriteString(writer, row, "provider", "provider");
        writer.WriteBoolean("isActive", row.GetProperty("isActive").GetBoolean());
        WriteString(writer, row, "healthStatus", "status");
        writer.WriteEndObject();
    }

    private static void WriteTableRow(Utf8JsonWriter writer, JsonElement row)
    {
        writer.WriteStartObject();
        WriteString(writer, row, "schema", "schema");
        WriteString(writer, row, "table", "table");
        WriteString(writer, row, "geometryColumn", "geometryColumn", nullable: true);
        WriteString(writer, row, "geometryType", "geometryType", nullable: true);
        writer.WritePropertyName("estimatedRows");
        if (row.TryGetProperty("estimatedRows", out var estimate) && estimate.ValueKind != JsonValueKind.Null)
            writer.WriteNumberValue(estimate.GetInt64());
        else
            writer.WriteNullValue();
        writer.WriteEndObject();
    }

    private static void WriteHiddenSchemas(Utf8JsonWriter writer, JsonElement root)
    {
        var count = 0;
        writer.WriteStartArray("hiddenSchemas");
        if (root.TryGetProperty("hiddenSchemas", out var schemas) && schemas.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in schemas.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } schema) continue;
                writer.WriteStringValue(schema);
                count++;
            }
        }
        writer.WriteEndArray();
        if (count > 0)
            writer.WriteString("hiddenSchemasReason", TableDiscoveryResponse.HiddenSchemasExplanation);
        else
            writer.WriteNull("hiddenSchemasReason");
    }

    private static void WriteString(Utf8JsonWriter writer, JsonElement row, string source, string target, bool nullable = false)
    {
        if (nullable && (!row.TryGetProperty(source, out var value) || value.ValueKind == JsonValueKind.Null))
            writer.WriteNull(target);
        else
            writer.WriteString(target, row.GetProperty(source).GetString());
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
