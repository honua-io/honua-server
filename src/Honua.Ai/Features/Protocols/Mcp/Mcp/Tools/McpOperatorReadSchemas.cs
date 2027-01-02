// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class McpListImportsArgument
{
    [JsonPropertyName("status")]
    public IReadOnlyList<string>? Status { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }

    [JsonPropertyName("cursor")]
    public string? Cursor { get; set; }
}

internal sealed class McpGetImportReportArgument
{
    [JsonPropertyName("reportId")]
    public string ReportId { get; set; } = string.Empty;

    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("offset")]
    public int? Offset { get; set; }

    [JsonPropertyName("limit")]
    public int? Limit { get; set; }
}

internal sealed class McpListProposalsArgument
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("requestedBy")]
    public string? RequestedBy { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(McpListImportsArgument))]
[JsonSerializable(typeof(McpGetImportReportArgument))]
[JsonSerializable(typeof(McpListProposalsArgument))]
internal sealed partial class McpOperatorReadJsonContext : JsonSerializerContext;

internal static class McpOperatorReadSchemas
{
    public static readonly JsonElement ListImportsInputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "status": {
              "type": "array",
              "items": {
                "type": "string",
                "enum": ["Queued", "Provisioning", "Running", "Succeeded", "Failed", "Cancelled"]
              },
              "description": "Optional status filter."
            },
            "limit": {
              "type": "integer",
              "minimum": 1,
              "maximum": 200,
              "default": 50
            },
            "cursor": {
              "type": "string"
            }
          }
        }
        """);

    public static readonly JsonElement ListImportsOutputSchema = Parse(
        """
        {
          "type": "object",
          "required": ["importCount", "imports"],
          "properties": {
            "importCount": { "type": "integer" },
            "nextCursor": { "type": ["string", "null"] },
            "imports": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["status", "createdAt", "updatedAt"],
                "properties": {
                  "jobId": { "type": ["string", "null"], "description": "The background job of the import. Null when it ran during its request or inside a processing job, and when the job record has expired." },
                  "reportId": { "type": ["string", "null"], "description": "Pass it to honua_get_import_report. Null when no report was saved." },
                  "dataset": {
                    "type": ["object", "null"],
                    "properties": {
                      "schema": { "type": ["string", "null"] },
                      "table": { "type": "string" }
                    }
                  },
                  "sourceName": { "type": ["string", "null"], "description": "The imported file." },
                  "status": { "type": "string" },
                  "outcome": {
                    "type": ["string", "null"],
                    "description": "running, succeeded, succeeded-with-issues, failed or cancelled. An import with rejected or repaired rows is succeeded-with-issues."
                  },
                  "rowsStored": { "type": ["integer", "null"] },
                  "rowsRejected": { "type": ["integer", "null"] },
                  "rowsRepaired": { "type": ["integer", "null"] },
                  "phase": { "type": ["string", "null"] },
                  "errorCode": { "type": ["string", "null"] },
                  "errorMessage": { "type": ["string", "null"] },
                  "correlationId": { "type": ["string", "null"] },
                  "definitionId": { "type": ["string", "null"] },
                  "requestedBy": { "type": ["string", "null"] },
                  "createdAt": { "type": "string" },
                  "updatedAt": { "type": "string" },
                  "completedAt": { "type": ["string", "null"] }
                }
              }
            }
          }
        }
        """);

    public static readonly JsonElement GetImportReportInputSchema = Parse(
        """
        {
          "type": "object",
          "required": ["reportId"],
          "additionalProperties": false,
          "properties": {
            "reportId": {
              "type": "string",
              "minLength": 1,
              "description": "The reportId of an import from honua_list_imports."
            },
            "action": {
              "type": "string",
              "enum": ["rejected", "repaired"],
              "description": "Optional row action filter."
            },
            "offset": {
              "type": "integer",
              "minimum": 0,
              "default": 0
            },
            "limit": {
              "type": "integer",
              "minimum": 1,
              "maximum": 200,
              "default": 50
            }
          }
        }
        """);

    public static readonly JsonElement GetImportReportOutputSchema = Parse(
        """
        {
          "type": "object",
          "required": ["reportId", "outcome", "rowsStored", "rowsRejected", "rowsRepaired", "categories", "warnings", "rows", "offset", "limit", "totalRows"],
          "properties": {
            "reportId": { "type": "string" },
            "dataset": {
              "type": "object",
              "properties": {
                "schema": { "type": ["string", "null"] },
                "table": { "type": "string" }
              }
            },
            "sourceName": { "type": "string" },
            "sourceFormat": { "type": ["string", "null"] },
            "outcome": { "type": "string" },
            "errorCode": { "type": ["string", "null"] },
            "errorMessage": { "type": ["string", "null"] },
            "rowsRead": { "type": ["integer", "null"] },
            "rowsStored": { "type": "integer" },
            "rowsRejected": { "type": "integer" },
            "rowsRepaired": { "type": "integer" },
            "categories": {
              "type": "object",
              "additionalProperties": { "type": "integer" },
              "description": "The number of rejected and repaired rows for each cause."
            },
            "warnings": { "type": "array", "items": { "type": "string" } },
            "rowListTruncated": { "type": "boolean" },
            "rejectedRowsTruncated": { "type": "boolean" },
            "offset": { "type": "integer" },
            "limit": { "type": "integer" },
            "totalRows": { "type": "integer" },
            "nextOffset": { "type": ["integer", "null"] },
            "rows": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["entry", "category", "action", "reason"],
                "properties": {
                  "entry": { "type": "integer" },
                  "sourceRow": { "type": ["integer", "null"] },
                  "featureId": { "type": ["string", "null"] },
                  "category": { "type": "string" },
                  "action": { "type": "string" },
                  "reason": { "type": "string" },
                  "field": { "type": ["string", "null"] }
                }
              }
            }
          }
        }
        """);

    public static readonly JsonElement ListProposalsInputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "status": {
              "type": "string",
              "enum": ["Planned", "AwaitingApproval", "Executing", "Submitted", "Reconciling", "Succeeded", "Failed", "Rejected", "RolledBack", "Cancelled", "Expired"],
              "description": "Optional status filter. When omitted, only active proposals are listed. An ended status (Succeeded, Failed, Rejected, RolledBack, Cancelled, Expired) lists the most recently ended proposals."
            },
            "kind": { "type": "string" },
            "requestedBy": { "type": "string" }
          }
        }
        """);

    public static readonly JsonElement ListProposalsOutputSchema = Parse(
        """
        {
          "type": "object",
          "required": ["proposalCount", "proposals"],
          "properties": {
            "proposalCount": { "type": "integer" },
            "truncated": { "type": "boolean", "description": "True when older ended proposals were left out." },
            "proposals": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["proposalId", "kind", "status", "summary", "riskLevel", "createdAt", "updatedAt"],
                "properties": {
                  "proposalId": { "type": "string" },
                  "kind": { "type": "string" },
                  "status": { "type": "string" },
                  "requestedBy": { "type": ["string", "null"] },
                  "requestedByAgent": { "type": ["string", "null"] },
                  "findingId": { "type": ["string", "null"] },
                  "summary": { "type": "string" },
                  "resolutionReason": { "type": ["string", "null"], "description": "Why the proposal ended the way it did." },
                  "riskLevel": { "type": "string" },
                  "createdAt": { "type": "string" },
                  "updatedAt": { "type": "string" }
                }
              }
            }
          }
        }
        """);

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
