// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;

namespace Honua.Server.Tests.Features.OperationsToolset;

internal static class AdminMigrationBacklogRatchet
{
    public const int MaxAllowedMigrationBacklog = 131;

    public static FrozenSet<string> FrozenMigrationBacklogIds { get; } = FrozenSet.ToFrozenSet(
    [
        "abortUploadSession",
        "acknowledgeImportReport",
        "acknowledgeObservabilityAlert",
        "acknowledgeOpsFinding",
        "activateGpProcessRelease",
        "addClientCertificateRevocation",
        "addInvestigationLink",
        "addInvestigationPin",
        "allocateNetworkTopologyDraftGeneration",
        "applyNetworkTopologyEditBatch",
        "assignFieldWorkflowSubmission",
        "attestObservabilityAuditGap",
        "cancelCompatibilityImportJob",
        "cancelConsoleJob",
        "cancelGeoServerImportJob",
        "cancelGeoservicesImportJob",
        "cancelImportUpload",
        "cancelMigrationRun",
        "cancelSceneJob",
        "cancelTileOperationJob",
        "commentFieldWorkflowSubmission",
        "compatibilityImportFileFromUrl",
        "completeMigrationRun",
        "completeUploadSession",
        "convergePlatformRelease",
        "createAlertRule",
        "createAlertZone",
        "createClientCertificatePrincipalMapping",
        "createClientCertificateTrustProfile",
        "createCoordinatedReleaseOperation",
        "createDeployOperation",
        "createFieldWorkflowExport",
        "createFormDraft",
        "createInvestigation",
        "createObjectStorageConnectionSetup",
        "createShareExport",
        "createUploadSession",
        "deactivateSceneDataset",
        "decideFieldWorkflowSubmission",
        "deleteAlertRule",
        "deleteAlertZone",
        "deleteImportedRaster",
        "deleteLayer",
        "deleteNetworkDataset",
        "deleteService",
        "deleteShareExport",
        "disableClientCertificatePrincipalMapping",
        "disableClientCertificateTrustProfile",
        "disconnectFeatureStreamSession",
        "disconnectOperationsStreamingSubscriber",
        "exportOgcTileCache",
        "generateScene",
        "goLiveFormDraft",
        "importFormXlsForm",
        "importGeocoderReferenceData",
        "importOgcApiFeaturesCollection",
        "importOgcCoverages",
        "importOgcWcsCoverages",
        "importRasterFile",
        "importTileCachePackage",
        "ingestArchiveScene",
        "ingestCityGmlScene",
        "ingestModelScene",
        "ingestPointCloudScene",
        "invalidateEnhancedQueryResultCache",
        "invalidateOperationsCache",
        "pauseAlertChannel",
        "pauseShareExport",
        "promoteDeployOperation",
        "promoteNetworkTopologyGeneration",
        "proposeOpsFinding",
        "publishCogArtifact",
        "publishGpProcessRelease",
        "putUploadSessionPart",
        "recordGeoServicesMigrationManifest",
        "recordGeoServicesMigrationParity",
        "recordMigrationRunScorecard",
        "recordMigrationRunStarted",
        "redriveAlertDeadLetters",
        "refreshMultidimCoverage",
        "registerMultidimCoverage",
        "registerNetworkDataset",
        "registerSceneDataset",
        "removeClientCertificateRevocation",
        "removeInvestigationLink",
        "removeInvestigationPin",
        "reopenFormVersion",
        "resetFeatureStreamConformanceSource",
        "resolveObservabilityAlert",
        "resolveServiceReplicaConflict",
        "resumeAlertChannel",
        "resumeShareExport",
        "retryConsoleJob",
        "retryTileOperationJob",
        "rollbackDeployOperation",
        "rollbackNetworkTopologyGeneration",
        "setAdminLayerRelationships",
        "setAdminLayerRelationshipsBatch",
        "setAlertRuleEnabled",
        "setOpsAutonomyPolicy",
        "setOpsAutonomySettings",
        "setServiceLayersEnabled",
        "startGeoServerImport",
        "startGeoservicesImport",
        "startMigrationBatch",
        "startOgcWfsImport",
        "startTileOperationJob",
        "submitDeployOperation",
        "submitGpProcessReleaseJob",
        "submitNetworkTopologyRebuild",
        "suppressObservabilityAlert",
        "syncAdminLayerSchema",
        "triggerShareExport",
        "unregisterMultidimCoverage",
        "updateAdminMetadataSchemas",
        "updateAdminPublishedLayerFilter",
        "updateAlertRule",
        "updateAlertZone",
        "updateClientCertificatePrincipalMapping",
        "updateClientCertificateTrustProfile",
        "updateFormDraft",
        "updateImportedRaster",
        "updateInvestigation",
        "updateLayerProtocols",
        "updateNetworkDataset",
        "updateSceneDataset",
        "updateServiceMapServer",
        "updateServiceSettingsCaps",
        "updateShareExport",
        "validateFormDraft",
        "warmOperationsCache",
    ], StringComparer.Ordinal);

    public static IReadOnlyList<string> Evaluate(
        IReadOnlyList<AdminMutationInventory.Entry> entries,
        int maxAllowed,
        IReadOnlySet<string> frozenIds)
    {
        var findings = new List<string>();
        if (frozenIds.Count != maxAllowed)
        {
            findings.Add(
                $"backlog-ceiling-drift: ceiling is {maxAllowed} but frozen allowlist has {frozenIds.Count} operation(s).");
        }

        var backlogIds = entries
            .Where(static entry => entry.Category == AdminMutationInventory.Classification.MigrationBacklog)
            .Select(static entry => entry.OpenApiOperationId)
            .ToHashSet(StringComparer.Ordinal);

        AppendCountFinding(backlogIds.Count, maxAllowed, findings);
        AppendMembershipFindings(backlogIds, frozenIds, findings);
        return findings;
    }

    private static void AppendCountFinding(int actualCount, int maxAllowed, List<string> findings)
    {
        if (actualCount > maxAllowed)
        {
            findings.Add(
                $"backlog-growth: MigrationBacklog has {actualCount} operation(s), exceeding ratchet ceiling {maxAllowed}.");
        }
        else if (actualCount < maxAllowed)
        {
            findings.Add(
                $"backlog-ceiling-stale: MigrationBacklog shrank to {actualCount}; lower ceiling from {maxAllowed}.");
        }
    }

    private static void AppendMembershipFindings(
        HashSet<string> backlogIds,
        IReadOnlySet<string> frozenIds,
        List<string> findings)
    {
        foreach (var added in backlogIds.Except(frozenIds, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            findings.Add(
                $"backlog-unfrozen: '{added}' cannot be added to MigrationBacklog; bind it in an admin operation catalog.");
        }

        foreach (var removed in frozenIds.Except(backlogIds, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            findings.Add(
                $"backlog-frozen-stale: '{removed}' left MigrationBacklog; remove it from FrozenMigrationBacklogIds.");
        }
    }
}
