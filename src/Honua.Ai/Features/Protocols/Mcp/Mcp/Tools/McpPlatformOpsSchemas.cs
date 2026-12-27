// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal static class McpPlatformOpsSchemas
{
    public static readonly JsonElement PlatformReleaseStatusInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {},
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement SupportedOperationKindsInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {},
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement DeployOperationsInputSchema = Parse(
        """
        {
          "type": "object",
          "properties": {
            "operationId": {
              "type": "string",
              "minLength": 1,
              "description": "Deploy-operation id."
            },
            "status": {
              "type": "string",
              "description": "Filter by status. RequiresApproval, the operation-handle name, is accepted as AwaitingApproval.",
              "enum": [
                "Planned",
                "AwaitingApproval",
                "RequiresApproval",
                "Submitted",
                "Reconciling",
                "Succeeded",
                "Failed",
                "RollbackRequested",
                "RolledBack",
                "ManualInterventionRequired"
              ]
            },
            "kind": {
              "type": "string",
              "enum": ["Deploy", "Rollback", "Migration", "MetadataRelease", "CoordinatedRelease"]
            },
            "page": {
              "type": "integer",
              "minimum": 1,
              "default": 1
            },
            "pageSize": {
              "type": "integer",
              "minimum": 1,
              "maximum": 200,
              "default": 50
            }
          },
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement ProposeRollbackInputSchema = Parse(
        """
        {
          "type": "object",
          "required": ["targetId"],
          "properties": {
            "targetId": {
              "type": "string",
              "minLength": 1,
              "description": "Deployment target id from honua_platform_release_status or honua_deploy_operations."
            },
            "toRevision": {
              "type": "string",
              "description": "Prior revision to roll forward to; omit for the target's latest prior succeeded revision."
            },
            "reason": {
              "type": "string",
              "description": "Reason recorded on the proposal."
            },
            "idempotencyKey": {
              "type": "string",
              "description": "Idempotency key for the forward Deploy operation."
            },
            "parameterOverrides": {
              "type": "object",
              "additionalProperties": { "type": "string" },
              "description": "Backend-specific parameters for the forward deploy."
            },
            "backupId": {
              "type": "string",
              "description": "RDS: name a cell snapshot. Compose: omit to use the newest verified backup."
            }
          },
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement ProposeFindingInputSchema = Parse(
        """
        {"type":"object","required":["findingId","candidateId"],"properties":{"findingId":{"type":"string","minLength":1,"maxLength":256,"description":"Finding id from honua_ops_findings."},"candidateId":{"type":"string","minLength":1,"maxLength":256,"description":"subject.targetId from honua_ops_findings (e.g. compose-local). Findings without a target (alert redrive, channel pause, DB admission) don't bind it to an action target."}},"additionalProperties":false}
        """);

    public static readonly JsonElement DeployPlanInputSchema = Parse(
        """
        {"type":"object","required":["targetId","desiredRevision"],"properties":{"targetId":{"type":"string","description":"Deployment target id from honua_platform_release_status or honua_deploy_operations.","minLength":1,"maxLength":256},"desiredRevision":{"type":"string","description":"Caller-selected immutable image or revision to deploy, from the approved release manifest; not inferred from a target id.","minLength":1,"maxLength":2048},"currentRevision":{"type":"string","maxLength":2048}},"additionalProperties":false}
        """);

    public static readonly JsonElement DeployMutationInputSchema = Parse(
        """
        {"type":"object","required":["targetId","desiredRevision"],"properties":{"targetId":{"type":"string","description":"Deployment target id from honua_platform_release_status or honua_deploy_operations.","minLength":1,"maxLength":256},"desiredRevision":{"type":"string","description":"Caller-selected immutable image or revision to deploy, from the approved release manifest; not inferred from a target id.","minLength":1,"maxLength":2048},"currentRevision":{"type":"string","maxLength":2048},"reason":{"type":"string","maxLength":2048},"idempotencyKey":{"type":"string","maxLength":256}},"additionalProperties":false}
        """);

    public static readonly JsonElement MetadataReleaseMutationInputSchema = Parse(
        """
        {"type":"object","required":["packageId","targetEnvironment","resourceSemanticId","newFieldName"],"properties":{"packageId":{"type":"string","description":"Caller-selected metadata release package id from the approved metadata release request.","minLength":1,"maxLength":256},"targetEnvironment":{"type":"string","description":"Caller-supplied. Target environment named by the approved metadata release request.","minLength":1,"maxLength":256},"resourceSemanticId":{"type":"string","description":"Caller-supplied. Semantic resource identifier from the approved metadata release request.","minLength":1,"maxLength":256},"newFieldName":{"type":"string","description":"Caller-authored new field name from the approved metadata release request.","minLength":1,"maxLength":256},"newFieldType":{"type":"string","maxLength":128},"dataPopulateWorkloadId":{"type":"string","description":"Workload that fills newFieldName. It must write no other field.","maxLength":256},"scriptId":{"type":"string","maxLength":256},"reason":{"type":"string","maxLength":2048},"idempotencyKey":{"type":"string","maxLength":256}},"additionalProperties":false}
        """);

    public static readonly JsonElement PlatformReleaseConvergenceInputSchema = Parse(
        """
        {"type":"object","properties":{"targetVersion":{"type":"string","minLength":1,"maxLength":128,"description":"Optional release to converge to (e.g. 2026.1-rc.3; honua- and v prefixes and a .0 patch are normalized). A mismatch with the declared release is rejected with code platform_release_version_mismatch."},"reason":{"type":"string","maxLength":2048},"idempotencyKey":{"type":"string","maxLength":256},"contractApproval":{"type":"object","description":"Database contract migrations this proposal asks approval for, copied from a contract-approval-required refusal. Approving the proposal applies exactly these scripts once; any other pending contract plan is refused and needs its own proposal.","properties":{"scripts":{"type":"array","description":"Contract migration script names the caller copies unchanged from the contract-approval-required refusal.","minItems":1,"maxItems":64,"uniqueItems":true,"items":{"type":"string","pattern":"^[A-Za-z0-9_./-]{1,240}$"}},"nonce":{"type":"string","description":"Approval nonce the caller copies unchanged from the same contract-approval-required refusal; it binds the approval to that exact plan.","minLength":1,"maxLength":256,"pattern":"^[A-Za-z0-9]+$"}},"required":["scripts","nonce"],"additionalProperties":false}},"additionalProperties":false}
        """);

    public static readonly JsonElement PlatformReleaseStatusOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": true,
          "required": ["releaseDeclared", "isCoVersioned", "serving", "execution", "skewedIds"],
          "properties": {
            "releaseVersion": { "type": ["string", "null"] },
            "releaseDeclared": { "type": "boolean" },
            "isCoVersioned": { "type": "boolean" },
            "serving": {
              "type": "array",
              "items": { "type": "object", "additionalProperties": true }
            },
            "execution": {
              "type": "array",
              "items": { "type": "object", "additionalProperties": true }
            },
            "skewedIds": {
              "type": "array",
              "items": { "type": "string" }
            }
          }
        }
        """);

    public static readonly JsonElement DeployOperationsOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": true,
          "required": ["items", "page", "pageSize", "totalCount", "hasMore"],
          "properties": {
            "items": {
              "type": "array",
              "items": { "type": "object", "additionalProperties": true }
            },
            "page": { "type": "integer" },
            "pageSize": { "type": "integer" },
            "totalCount": { "type": "integer" },
            "hasMore": { "type": "boolean" }
          }
        }
        """);

    public static readonly JsonElement SupportedOperationKindsOutputSchema = Parse(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["supportedKinds"],
          "properties": {
            "supportedKinds": {
              "type": "array",
              "items": {
                "type": "string",
                "enum": ["AdminConfigChange", "Deploy", "Geoprocess", "MetadataRelease", "Seed"]
              },
              "uniqueItems": true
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
