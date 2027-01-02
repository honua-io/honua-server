// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal static class McpOpsObservabilitySchemas
{
    public static readonly JsonElement OpsHealthInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {},
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement OpsFindingsInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {
            "findingId": {
              "type": "string",
              "minLength": 1,
              "description": "Deterministic finding identifier to fetch one finding."
            },
            "severity": {
              "type": "string",
              "enum": ["Info", "Warning", "Critical"],
              "description": "Optional list-mode severity filter."
            },
            "rule": {
              "type": "string",
              "description": "Optional kebab-case finding rule filter."
            }
          },
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement AlertEventsInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {
            "source": {
              "type": "string",
              "enum": ["gis", "ops"],
              "description": "gis for alert-rule events, ops for operations notifications not linked to a rule."
            },
            "severity": {
              "type": "string",
              "enum": ["info", "warning", "critical"]
            },
            "rule": {
              "type": "string",
              "description": "Source alert-rule identifier or name."
            },
            "lifecycleState": {
              "type": "string",
              "enum": ["open", "acknowledged", "suppressed", "resolved"]
            },
            "from": {
              "type": "string",
              "format": "date-time"
            },
            "to": {
              "type": "string",
              "format": "date-time"
            },
            "pageSize": {
              "type": "integer",
              "minimum": 1
            },
            "cursor": {
              "type": "string"
            }
          },
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement OperateEventsInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {
            "kind": {
              "type": "array",
              "items": {
                "type": "string",
                "enum": ["alert", "audit", "job", "release", "syncConflict", "temporalOp", "log"]
              }
            },
            "correlationId": {
              "type": "string"
            },
            "operationId": {
              "type": "string"
            },
            "releaseId": {
              "type": "string"
            },
            "from": {
              "type": "string",
              "format": "date-time"
            },
            "to": {
              "type": "string",
              "format": "date-time"
            },
            "pageSize": {
              "type": "integer",
              "minimum": 1
            },
            "cursor": {
              "type": "string"
            }
          },
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement OpsEventsInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {
            "from": {
              "type": "string",
              "format": "date-time",
              "description": "Only events that occurred at or after this time."
            },
            "to": {
              "type": "string",
              "format": "date-time",
              "description": "Only events that occurred at or before this time."
            },
            "kind": {
              "type": "string",
              "description": "Only events of this kind, exactly as kind reads in an answer, for example 'CloudWatch Alarm State Change'."
            },
            "pageSize": {
              "type": "integer",
              "minimum": 1,
              "maximum": 200
            },
            "cursor": {
              "type": "string",
              "description": "nextCursor from the previous answer, with the same filters."
            }
          },
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement OpsRecentErrorsInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {
            "kind": {
              "type": "string",
              "enum": ["all", "errors", "slowQueries"],
              "description": "Defaults to all; restrict to errors or slowQueries."
            },
            "service": {
              "type": "string",
              "description": "Optional service name filter."
            },
            "layerId": {
              "type": "string",
              "description": "Optional layer identifier filter."
            },
            "pageSize": {
              "type": "integer",
              "minimum": 1,
              "maximum": 200,
              "description": "Maximum number of rows returned per list (default 50, max 200)."
            }
          },
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement OpsHealthOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": true,
          "required": ["generatedAt", "overallStatus", "health", "servingLatency", "geoprocessing", "alertDispatch", "deploy", "database"],
          "properties": {
            "generatedAt": {
              "type": "string",
              "format": "date-time"
            },
            "overallStatus": {
              "type": "string"
            },
            "health": {
              "type": "object",
              "additionalProperties": true
            },
            "servingLatency": {
              "type": "object",
              "additionalProperties": true
            },
            "geoprocessing": {
              "type": "object",
              "additionalProperties": true
            },
            "alertDispatch": {
              "type": "object",
              "additionalProperties": true
            },
            "deploy": {
              "type": "object",
              "additionalProperties": true
            },
            "database": {
              "type": "object",
              "additionalProperties": true
            }
          }
        }
        """);

    public static readonly JsonElement OpsFindingsOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": true,
          "required": ["generatedAt", "findings"],
          "properties": {
            "findings": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": true,
                "required": ["id", "rule", "severity", "title", "explanation", "detectedAt", "subject", "evidenceRefs"]
              }
            }
          }
        }
        """);

    public static readonly JsonElement AlertEventsOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": true,
          "required": ["items"],
          "properties": {
            "items": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": true,
                "required": ["eventId", "ruleId", "source", "serviceId", "severity", "occurredAt", "incidentStatus", "incidentDurationMs", "lifecycleStatus", "resourceRef"],
                "if": { "properties": { "source": { "const": "ops" } } },
                "then": {
                  "not": { "anyOf": [{ "required": ["layerId"] }, { "required": ["objectId"] }, { "required": ["triggerType"] }] }
                },
                "else": { "required": ["layerId", "objectId", "triggerType"] }
              }
            },
            "nextCursor": {
              "type": "string"
            }
          }
        }
        """);

    public static readonly JsonElement OperateEventsOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": true,
          "required": ["items"],
          "properties": {
            "items": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": true,
                "required": ["eventId", "kind", "severity", "occurredAt", "title"]
              }
            },
            "partialResult": {
              "type": "boolean"
            },
            "nextCursor": {
              "type": "string"
            },
            "sourceErrors": {
              "type": "object",
              "additionalProperties": { "type": "string" }
            }
          }
        }
        """);

    public static readonly JsonElement OpsEventsOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["items", "hasMore", "retentionDays", "keptSince", "collecting"],
          "properties": {
            "items": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["id", "kind", "source", "occurredAt", "receivedAt"],
                "properties": {
                  "id": { "type": "string" },
                  "kind": { "type": "string" },
                  "source": { "type": "string" },
                  "occurredAt": { "type": "string", "format": "date-time" },
                  "receivedAt": { "type": "string", "format": "date-time" },
                  "alarm": { "type": "string" },
                  "deployment": { "type": "string" },
                  "resource": { "type": "string" },
                  "findingId": { "type": "string" },
                  "findingTitle": { "type": "string" }
                }
              }
            },
            "hasMore": { "type": "boolean" },
            "nextCursor": { "type": "string" },
            "retentionDays": { "type": "integer" },
            "keptSince": { "type": "string", "format": "date-time" },
            "collecting": { "type": "boolean" }
          }
        }
        """);

    public static readonly JsonElement OpsRecentErrorsOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": true,
          "required": ["generatedAt", "errors", "slowQueries"],
          "properties": {
            "generatedAt": {
              "type": "string",
              "format": "date-time"
            },
            "errors": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": true,
                "required": ["recordedAt", "statusCode", "message", "errorType", "layerIds"]
              }
            },
            "slowQueries": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": true,
                "required": ["recordedAt", "queryType", "durationMs", "layerIds"]
              }
            },
            "partialResult": {
              "type": "boolean"
            },
            "sourceErrors": {
              "type": "object",
              "additionalProperties": { "type": "string" }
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
