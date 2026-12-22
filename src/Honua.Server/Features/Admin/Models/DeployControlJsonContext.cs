// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.ControlPlane;
using Honua.Infrastructure.Monitoring;

namespace Honua.Server.Features.Admin.Models;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(EvidencePosture))]
[JsonSerializable(typeof(EvidenceSourceEnvelope))]
[JsonSerializable(typeof(EvidenceSourceCoverage))]
[JsonSerializable(typeof(DeployPreflightResponse))]
[JsonSerializable(typeof(DeployPreflightReadiness))]
[JsonSerializable(typeof(DeployPreflightMigration))]
[JsonSerializable(typeof(DeployPreflightMigrationClassification))]
[JsonSerializable(typeof(Honua.Infrastructure.Monitoring.MigrationBackupHookStatus))]
[JsonSerializable(typeof(DeployPreflightDatabaseCompatibility))]
[JsonSerializable(typeof(DeployPreflightDatabaseSessionSettings))]
[JsonSerializable(typeof(DeployPreflightPlatformRelease))]
[JsonSerializable(typeof(DeployPreflightPlaneProjection))]
[JsonSerializable(typeof(DeployPlanRequest))]
[JsonSerializable(typeof(CreateDeployOperationRequest))]
[JsonSerializable(typeof(CreateMetadataReleaseOperationRequest))]
[JsonSerializable(typeof(SubmitDeployOperationRequest))]
[JsonSerializable(typeof(PromoteDeployOperationRequest))]
[JsonSerializable(typeof(ReleaseRestoreCellRequest))]
[JsonSerializable(typeof(RollbackDeployOperationRequest))]
[JsonSerializable(typeof(PlatformReleaseConvergeRequest))]
[JsonSerializable(typeof(PlatformReleaseConvergeResponse))]
[JsonSerializable(typeof(PlatformReleaseConvergeTargetOutcome))]
[JsonSerializable(typeof(DeployPlanResponse))]
[JsonSerializable(typeof(DeployPlanTargetResponse))]
[JsonSerializable(typeof(DeployBackendCapabilitiesResponse))]
[JsonSerializable(typeof(DeployOperationResponse))]
[JsonSerializable(typeof(DeployHumanApprovalReviewResponse))]
[JsonSerializable(typeof(DeployProtectionResponse))]
[JsonSerializable(typeof(DeployOperationListResponse))]
[JsonSerializable(typeof(MetadataReleaseContextResponse))]
[JsonSerializable(typeof(MetadataRollbackPlanResponse))]
[JsonSerializable(typeof(MetadataEvidenceRefResponse))]
[JsonSerializable(typeof(DeployRequestFingerprintPayload))]
internal sealed partial class DeployControlJsonContext : JsonSerializerContext
{
}
