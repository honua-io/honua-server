// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.WorkflowPackages;

internal static partial class WorkflowPackageLog
{
    [LoggerMessage(118500, LogLevel.Information, "Workflow node registry listed {NodeCount} nodes with version {RegistryVersion}")]
    public static partial void NodeRegistryListed(ILogger logger, int nodeCount, string registryVersion);

    [LoggerMessage(118501, LogLevel.Warning, "Workflow node provider {ProviderId} failed")]
    public static partial void NodeProviderFailed(ILogger logger, string providerId, Exception exception);

    [LoggerMessage(118502, LogLevel.Information, "Workflow package {PackageId} saved with {NodeCount} nodes")]
    public static partial void PackageSaved(ILogger logger, string packageId, int nodeCount);

    [LoggerMessage(118503, LogLevel.Information, "Workflow package {PackageId} version {Version} created with hash {PackageHash}")]
    public static partial void PackageVersionCreated(ILogger logger, string packageId, int version, string packageHash);

    [LoggerMessage(118504, LogLevel.Information, "Workflow package {PackageId} version {Version} dry run completed in estimated {EstimatedDurationSeconds}s")]
    public static partial void PackageDryRunCompleted(
        ILogger logger,
        string packageId,
        int version,
        int estimatedDurationSeconds);

    [LoggerMessage(118505, LogLevel.Information, "Workflow package {PackageId} version {Version} published as {PublicationId} targeting {Target}")]
    public static partial void PackagePublished(
        ILogger logger,
        string packageId,
        int version,
        string publicationId,
        string target);

    [LoggerMessage(118506, LogLevel.Information, "Workflow package {PackageId} version {Version} publication {PublicationId} started run {RunId}")]
    public static partial void PackagePublicationRunStarted(
        ILogger logger,
        string packageId,
        int version,
        string publicationId,
        string runId);

    [LoggerMessage(118507, LogLevel.Information, "Workflow package {PackageId} version {Version} publication {PublicationId} emitted metadata release package {ReleasePackageId}")]
    public static partial void WorkflowReleaseArtifactEmitted(
        ILogger logger,
        string packageId,
        int version,
        string publicationId,
        Guid releasePackageId);

    [LoggerMessage(118508, LogLevel.Warning, "Workflow package {PackageId} version {Version} publication {PublicationId} failed to emit a metadata release package; the publication is saved and the artifact can be re-emitted")]
    public static partial void WorkflowReleaseArtifactFailed(
        ILogger logger,
        string packageId,
        int version,
        string publicationId,
        Exception exception);

    [LoggerMessage(118509, LogLevel.Warning, "Workflow package {PackageId} version {Version} schedule publication {PublicationId} refused: no durable workflow definition store is composed, so the publication would have no durable record")]
    public static partial void SchedulePublicationRefusedWithoutDurableStore(
        ILogger logger,
        string packageId,
        int version,
        string publicationId);

    [LoggerMessage(118511, LogLevel.Warning, "Workflow schedule publication {PublicationId} definition {WorkflowDefinitionId} was not persisted; the publication row was removed")]
    public static partial void ScheduleDefinitionPersistFailed(
        ILogger logger,
        string publicationId,
        string workflowDefinitionId,
        Exception exception);

    [LoggerMessage(118512, LogLevel.Information, "Workflow schedule publication {PublicationId} was disabled because publication {SupersedingPublicationId} now schedules the same package")]
    public static partial void SchedulePublicationSuperseded(
        ILogger logger,
        string publicationId,
        string supersedingPublicationId);

    [LoggerMessage(118513, LogLevel.Warning, "Workflow schedule publication {PublicationId} could not be disabled after publication {SupersedingPublicationId} scheduled the same package; both may fire until it is disabled")]
    public static partial void SchedulePublicationSupersedeFailed(
        ILogger logger,
        string publicationId,
        string supersedingPublicationId,
        Exception exception);
}
