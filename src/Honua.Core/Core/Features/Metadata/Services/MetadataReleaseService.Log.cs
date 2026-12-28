// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Metadata.Services;

internal static partial class MetadataReleaseServiceLog
{
    [LoggerMessage(
        EventId = 116300,
        Level = LogLevel.Information,
        Message = "Metadata release inventory projected for environment {Environment} revision {Revision} with {EntryCount} entries.")]
    public static partial void InventoryProjected(
        ILogger logger,
        string environment,
        long revision,
        int entryCount);

    [LoggerMessage(
        EventId = 116301,
        Level = LogLevel.Information,
        Message = "Metadata release bindings resolved for {EnvironmentCount} environments and {SemanticIdCount} semantic ids with {BindingCount} bindings.")]
    public static partial void BindingsResolved(
        ILogger logger,
        int environmentCount,
        int semanticIdCount,
        int bindingCount);

    [LoggerMessage(
        EventId = 116302,
        Level = LogLevel.Information,
        Message = "Metadata release package {PackageId} created from {SourceEnvironment} revision {SourceRevision} for {TargetEnvironmentCount} targets and {EntryCount} entries.")]
    public static partial void PackageCreated(
        ILogger logger,
        Guid packageId,
        string sourceEnvironment,
        long sourceRevision,
        int targetEnvironmentCount,
        int entryCount);

    [LoggerMessage(
        EventId = 116303,
        Level = LogLevel.Information,
        Message = "Metadata release package {PackageId} exported as GitOps manifest with {EntryCount} entries.")]
    public static partial void ManifestExported(
        ILogger logger,
        Guid packageId,
        int entryCount);

    [LoggerMessage(
        EventId = 116305,
        Level = LogLevel.Information,
        Message = "Metadata release package {PackageId} emitted for workflow package {WorkflowPackageId} v{WorkflowPackageVersion} (publication {PublicationId}) targeting {TargetEnvironmentCount} environments.")]
    public static partial void WorkflowPackageEmitted(
        ILogger logger,
        Guid packageId,
        string workflowPackageId,
        int workflowPackageVersion,
        string publicationId,
        int targetEnvironmentCount);

    [LoggerMessage(
        EventId = 116304,
        Level = LogLevel.Information,
        Message = "Metadata release packages listed: {Count} summaries (limit {Limit}, offset {Offset}).")]
    public static partial void PackagesListed(
        ILogger logger,
        int count,
        int limit,
        int offset);
}
