// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Ai.Protocols.Mcp.Studio;

internal static class StudioDraftRevisionMcpSchemas
{
    public static readonly JsonElement ListRevisionsArgumentSchema = Parse("""
        {"type":"object","required":["draftId"],"additionalProperties":false,"properties":{
          "draftId":{"type":"string","format":"uuid"},
          "limit":{"type":"integer","minimum":1,"maximum":100},
          "beforeGeneration":{"type":"integer","minimum":1}}}
        """);

    public static readonly JsonElement GetRevisionArgumentSchema = Parse("""
        {"type":"object","required":["draftId","generation"],"additionalProperties":false,"properties":{
          "draftId":{"type":"string","format":"uuid"},
          "generation":{"type":"integer","minimum":1}}}
        """);

    public static readonly JsonElement RestoreRevisionArgumentSchema = Parse("""
        {"type":"object","required":["draftId","targetGeneration","expectedGeneration"],"additionalProperties":false,"properties":{
          "draftId":{"type":"string","format":"uuid"},
          "targetGeneration":{"type":"integer","minimum":1},
          "expectedGeneration":{"type":"integer","minimum":1},
          "idempotencyKey":{"type":"string","minLength":1,"maxLength":200}}}
        """);

    public static readonly JsonElement ListRevisionsOutputSchema = Parse("""
        {"type":"object","required":["draftId","currentGeneration","revisions"],"properties":{
          "draftId":{"type":"string","format":"uuid"},
          "currentGeneration":{"type":"integer","minimum":1},
          "revisions":{"type":"array","items":{"type":"object","required":["generation","updatedAt"],"properties":{
            "generation":{"type":"integer","minimum":1},
            "updatedBy":{"type":["string","null"]},
            "updatedAt":{"type":"string","format":"date-time"}}}},
          "nextBeforeGeneration":{"type":["integer","null"],"minimum":1}}}
        """);

    public static readonly JsonElement GetRevisionOutputSchema = Parse("""
        {"type":"object","required":["draftId","generation","envelope","updatedAt"],"properties":{
          "draftId":{"type":"string","format":"uuid"},
          "generation":{"type":"integer","minimum":1},
          "envelope":{"type":"object"},
          "updatedBy":{"type":["string","null"]},
          "updatedAt":{"type":"string","format":"date-time"}}}
        """);

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
