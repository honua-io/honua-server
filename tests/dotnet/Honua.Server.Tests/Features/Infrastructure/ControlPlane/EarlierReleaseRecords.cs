// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

// Records as an earlier build stored them. The JSON and its fingerprints are fixed text: building them with the current
// code would make every compatibility test compare the current format with itself.
internal static class EarlierReleaseRecords
{
    public const string MetadataKey = "legacy-meta-key";

    private const string Plan = """
        {"packageId":"PACKAGE","targetEnvironment":"production","resourceSemanticId":"parcels","newFieldName":"owner_email",
         "script":{"scriptId":"add-owner_email","reversible":true,"forwardOperations":[
           {"kind":0,"resourceSemanticId":"parcels","fieldName":"owner_email","fieldType":"String","nullable":true}]},
         "dataPopulateWorkloadId":"populate-owner-email"}
        """;

    public static WorkflowOperationRecord Metadata(string operationId)
        => Read($$"""
            {"operationId":"{{operationId}}","kind":3,"status":2,
             "createdAt":"2026-12-20T00:00:00+00:00","updatedAt":"2026-12-20T00:00:00+00:00",
             "audit":{"requestedBy":"tester","idempotencyKey":"{{MetadataKey}}",
               "requestFingerprint":"745dcd6a1f166a30f63fc754e1522469df53c27ca24fb7add6a05b0636817d8b"},
             "metadataRelease":{"packageId":"pkg-legacy","desiredRevision":"pkg-legacy","targetEnvironment":"production",
               "currentStage":0,"executionPlan":{{Plan.Replace("PACKAGE", "pkg-legacy", StringComparison.Ordinal)}} } }
            """);

    public static WorkflowOperationRecord Coordinated(string operationId)
        => Read($$"""
            {"operationId":"{{operationId}}","kind":4,"status":2,
             "createdAt":"2026-12-20T00:00:00+00:00","updatedAt":"2026-12-20T00:00:00+00:00",
             "audit":{"requestedBy":"tester","idempotencyKey":"pkg-coord-legacy",
               "requestFingerprint":"4bb2ee6fc348ea0375cba6768be6484b24300a9be670e1b6b9490897a53f5d01"},
             "coordinatedRelease":{"packageId":"pkg-coord-legacy","targetEnvironment":"production",
               "container":{"targetId":"ecs-prod","desiredImage":"ghcr.io/honua/server:2026.12.0"},
               "metadataPlan":{{Plan.Replace("PACKAGE", "pkg-coord-legacy", StringComparison.Ordinal)}},
               "currentStep":0,"steps":[] } }
            """);

    private static WorkflowOperationRecord Read(string json)
        => JsonSerializer.Deserialize(json, ControlPlaneJsonContext.Default.WorkflowOperationRecord)!;
}
