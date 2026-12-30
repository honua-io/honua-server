// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Metadata.Services;

public sealed class MetadataCompatibilityPrevalidationService(
    IMetadataV2EnvironmentSnapshotReader snapshotReader,
    IMetadataReleasePackageStore packageStore,
    TimeProvider? timeProvider,
    ILogger<MetadataCompatibilityPrevalidationService> logger) : IMetadataCompatibilityPrevalidationService
{
    private const int MaxDataScripts = 100;
    private const int MaxScriptFields = 1000;
    private static readonly ActivitySource ActivitySource = new("Honua.Core.Metadata");

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<MetadataCompatibilityReport> PrevalidateAsync(
        MetadataCompatibilityPrevalidationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var targetEnvironment = NormalizeTargetEnvironment(request.TargetEnvironment);
        var dataScripts = ValidateDataScripts(request.DataScripts);

        using var activity = ActivitySource.StartActivity(
            "honua.metadata.compatibility.prevalidate",
            ActivityKind.Internal);
        activity?.SetTag("metadata.target_environment", targetEnvironment);
        activity?.SetTag("metadata.script.count", dataScripts.Count);

        MetadataCompatibilityPrevalidationLog.Started(logger, targetEnvironment, dataScripts.Count);

        var package = await ResolvePackageAsync(request, targetEnvironment, dataScripts.Count, cancellationToken)
            .ConfigureAwait(false);
        if (package.Report is not null)
        {
            TagReport(activity, package.Report);
            return package.Report;
        }

        var resolvedPackage = package.Package!;
        activity?.SetTag("metadata.package_id", resolvedPackage.PackageId);
        activity?.SetTag("metadata.source_revision", resolvedPackage.SourceRevision);

        var sourceSnapshot = await snapshotReader.GetByRevisionAsync(
                resolvedPackage.SourceEnvironment,
                resolvedPackage.SourceRevision,
                cancellationToken)
            .ConfigureAwait(false);
        if (sourceSnapshot is null)
        {
            MetadataCompatibilityPrevalidationLog.StateUnavailable(
                logger,
                resolvedPackage.PackageId,
                resolvedPackage.SourceEnvironment,
                targetEnvironment,
                "source-revision");
            var report = MetadataCompatibilityAnalyzer.CreateUnavailableReport(
                resolvedPackage,
                targetEnvironment,
                _timeProvider.GetUtcNow(),
                resolvedPackage.SourceEnvironment,
                $"source revision {resolvedPackage.SourceRevision}",
                "unavailable",
                "The release package source graph revision is unavailable.",
                dataScripts.Count);
            TagReport(activity, report);
            return report;
        }

        var targetSnapshot = await snapshotReader.GetCurrentAsync(targetEnvironment, cancellationToken)
            .ConfigureAwait(false);
        if (targetSnapshot is null)
        {
            MetadataCompatibilityPrevalidationLog.StateUnavailable(
                logger,
                resolvedPackage.PackageId,
                resolvedPackage.SourceEnvironment,
                targetEnvironment,
                "target-current");
            var report = MetadataCompatibilityAnalyzer.CreateUnavailableReport(
                resolvedPackage,
                targetEnvironment,
                _timeProvider.GetUtcNow(),
                targetEnvironment,
                "target current Metadata v2 graph",
                "unavailable",
                "The target environment graph snapshot is unavailable.",
                dataScripts.Count);
            TagReport(activity, report);
            return report;
        }

        var compatibilityReport = MetadataCompatibilityAnalyzer.Analyze(
            resolvedPackage,
            sourceSnapshot,
            targetSnapshot,
            dataScripts,
            _timeProvider.GetUtcNow());
        TagReport(activity, compatibilityReport);

        MetadataCompatibilityPrevalidationLog.Completed(
            logger,
            resolvedPackage.PackageId,
            targetEnvironment,
            compatibilityReport.Status,
            compatibilityReport.Findings.Count,
            compatibilityReport.UncoveredErrorCount,
            compatibilityReport.CoveredErrorCount,
            compatibilityReport.AffectedDependents.Count);

        return compatibilityReport;
    }

    private async Task<PackageResolution> ResolvePackageAsync(
        MetadataCompatibilityPrevalidationRequest request,
        string targetEnvironment,
        int scriptCount,
        CancellationToken cancellationToken)
    {
        var hasId = request.ReleasePackageId is { } packageId && packageId != Guid.Empty;
        if (request.ReleasePackageId == Guid.Empty)
        {
            throw new ArgumentException("ReleasePackageId must not be empty.", nameof(request));
        }

        var hasInline = request.ReleasePackage is not null;
        if (hasId == hasInline)
        {
            throw new ArgumentException("Exactly one of ReleasePackageId or ReleasePackage is required.", nameof(request));
        }

        if (hasInline)
        {
            ValidateInlinePackage(request.ReleasePackage!);
            return ResolveAllowedTarget(request.ReleasePackage!, targetEnvironment, scriptCount);
        }

        // hasInline is false here, and hasId != hasInline was already enforced
        // above, so ReleasePackageId is guaranteed present; the pattern below
        // makes that explicit instead of null-forgiving the property repeatedly.
        if (request.ReleasePackageId is not { } releasePackageId)
        {
            throw new ArgumentException("ReleasePackageId must not be empty.", nameof(request));
        }

        var persisted = await packageStore.GetAsync(releasePackageId, cancellationToken).ConfigureAwait(false);
        if (persisted is not null)
        {
            return ResolveAllowedTarget(persisted, targetEnvironment, scriptCount);
        }

        MetadataCompatibilityPrevalidationLog.StateUnavailable(
            logger,
            releasePackageId,
            "unknown",
            targetEnvironment,
            "package");
        var report = MetadataCompatibilityAnalyzer.CreateUnavailableReport(
            null,
            targetEnvironment,
            _timeProvider.GetUtcNow(),
            releasePackageId.ToString("D"),
            "persisted release package",
            "not found",
            "The requested metadata release package was not found.",
            scriptCount);
        return new PackageResolution(null, report);
    }

    private PackageResolution ResolveAllowedTarget(
        MetadataReleasePackage package,
        string targetEnvironment,
        int scriptCount)
    {
        if (IsDeclaredTargetEnvironment(package, targetEnvironment))
        {
            return new PackageResolution(package, null);
        }

        var report = MetadataCompatibilityAnalyzer.CreateDisallowedTargetReport(
            package,
            targetEnvironment,
            _timeProvider.GetUtcNow(),
            scriptCount);
        MetadataCompatibilityPrevalidationLog.Completed(
            logger,
            package.PackageId,
            targetEnvironment,
            report.Status,
            report.Findings.Count,
            report.UncoveredErrorCount,
            report.CoveredErrorCount,
            report.AffectedDependents.Count);
        return new PackageResolution(null, report);
    }

    private static bool IsDeclaredTargetEnvironment(MetadataReleasePackage package, string targetEnvironment)
        => package.TargetEnvironments is not null
            && package.TargetEnvironments.Any(target =>
                !string.IsNullOrWhiteSpace(target)
                && string.Equals(target.Trim(), targetEnvironment, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeTargetEnvironment(string targetEnvironment)
        => string.IsNullOrWhiteSpace(targetEnvironment)
            ? throw new ArgumentException("TargetEnvironment is required.", nameof(targetEnvironment))
            : targetEnvironment.Trim();

    private static void ValidateInlinePackage(MetadataReleasePackage package)
    {
        if (package.Metadata is null)
            throw new ArgumentException("ReleasePackage.Metadata is required.");
        if (string.IsNullOrWhiteSpace(package.Metadata.Name))
            throw new ArgumentException("ReleasePackage.Metadata.Name is required.");
        if (string.IsNullOrWhiteSpace(package.SourceEnvironment))
            throw new ArgumentException("ReleasePackage.SourceEnvironment is required.");
        if (package.Entries is null)
            throw new ArgumentException("ReleasePackage.Entries must be an array.");
        ValidatePackageEntries(package.Entries);
    }

    private static void ValidatePackageEntries(IReadOnlyList<MetadataReleaseEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry is null)
                throw new ArgumentException("ReleasePackage.Entries cannot contain null entries.");
            if (string.IsNullOrWhiteSpace(entry.SemanticId))
                throw new ArgumentException("ReleasePackage.Entries cannot contain an entry with a blank semanticId.");
            if (entry.SourceField is not null && string.IsNullOrWhiteSpace(entry.SourceField.ParentResourceId))
                throw new ArgumentException("ReleasePackage.Entries cannot contain a sourceField with a blank parentResourceId.");
        }
    }

    private static IReadOnlyList<MetadataDataScriptEntry> ValidateDataScripts(
        IReadOnlyList<MetadataDataScriptEntry>? dataScripts)
    {
        if (dataScripts is null)
        {
            throw new ArgumentException("DataScripts must be an array.", nameof(dataScripts));
        }

        if (dataScripts.Count > MaxDataScripts)
        {
            throw new ArgumentException($"DataScripts cannot contain more than {MaxDataScripts} entries.", nameof(dataScripts));
        }

        foreach (var script in dataScripts)
        {
            if (script is null)
            {
                throw new ArgumentException("DataScripts cannot contain null entries.", nameof(dataScripts));
            }

            if (string.IsNullOrWhiteSpace(script.ScriptId))
            {
                throw new ArgumentException("DataScripts cannot contain a script with a blank scriptId.", nameof(dataScripts));
            }

            ValidateCollection(script.DeclaredOperations, script.ScriptId, "declaredOperations", nameof(dataScripts));

            ValidateContract(script.BeforeContract, script.ScriptId, "beforeContract");
            ValidateContract(script.AfterContract, script.ScriptId, "afterContract");
        }

        return dataScripts;
    }

    private static void ValidateContract(
        MetadataDataScriptContract? contract,
        string scriptId,
        string propertyName)
    {
        if (contract is null)
        {
            return;
        }

        ValidateCollection(contract.Resources, scriptId, $"{propertyName}.resources", propertyName);

        var fieldCount = 0;
        foreach (var resource in contract.Resources)
        {
            if (string.IsNullOrWhiteSpace(resource.SemanticId))
            {
                throw new ArgumentException($"Data script '{scriptId}' contains a contract resource with a blank semanticId.", propertyName);
            }

            ValidateCollection(resource.Fields, scriptId, $"{propertyName}.resources.fields", propertyName);
            ValidateCollection(resource.RequiredIdentifiers, scriptId, $"{propertyName}.resources.requiredIdentifiers", propertyName);
            ValidateCollection(resource.Domains, scriptId, $"{propertyName}.resources.domains", propertyName);
            ValidateCollection(resource.Indexes, scriptId, $"{propertyName}.resources.indexes", propertyName);
            ValidateCollection(resource.Capabilities, scriptId, $"{propertyName}.resources.capabilities", propertyName);
            ValidateCollection(resource.SupportedFormats, scriptId, $"{propertyName}.resources.supportedFormats", propertyName);

            foreach (var field in resource.Fields)
            {
                ValidateCollection(field.SemanticRoles, scriptId, $"{propertyName}.resources.fields.semanticRoles", propertyName);
                ValidateCollection(field.Domains, scriptId, $"{propertyName}.resources.fields.domains", propertyName);
                ValidateCollection(field.Indexes, scriptId, $"{propertyName}.resources.fields.indexes", propertyName);
            }

            if (resource.Storage is not null)
            {
                ValidateCollection(resource.Storage.Capabilities, scriptId, $"{propertyName}.resources.storage.capabilities", propertyName);
            }

            fieldCount += resource.Fields.Count;
            if (fieldCount > MaxScriptFields)
            {
                throw new ArgumentException(
                    $"Data script '{scriptId}' cannot declare more than {MaxScriptFields} contract fields.",
                    propertyName);
            }
        }
    }

    private static void ValidateCollection<T>(
        IReadOnlyList<T>? values,
        string scriptId,
        string collectionPath,
        string propertyName)
    {
        if (values is null)
        {
            throw new ArgumentException($"Data script '{scriptId}' {collectionPath} must be an array.", propertyName);
        }

        if (values.Any(value => value is null))
        {
            throw new ArgumentException(
                $"Data script '{scriptId}' {collectionPath} cannot contain null entries.",
                propertyName);
        }
    }

    private static void TagReport(Activity? activity, MetadataCompatibilityReport report)
    {
        activity?.SetTag("metadata.status", report.Status.ToString());
        activity?.SetTag("metadata.finding.count", report.Findings.Count);
        activity?.SetTag("metadata.uncovered_error.count", report.UncoveredErrorCount);
        activity?.SetTag("metadata.covered_error.count", report.CoveredErrorCount);
        activity?.SetTag("metadata.dependent.count", report.AffectedDependents.Count);
        if (report.TargetRevision is { } targetRevision)
        {
            activity?.SetTag("metadata.target_revision", targetRevision);
        }
    }

    private sealed record PackageResolution(
        MetadataReleasePackage? Package,
        MetadataCompatibilityReport? Report);
}

internal static partial class MetadataCompatibilityPrevalidationLog
{
    [LoggerMessage(
        EventId = 116400,
        Level = LogLevel.Information,
        Message = "Metadata compatibility prevalidation started for target environment {TargetEnvironment} with {ScriptCount} scripts.")]
    public static partial void Started(
        ILogger logger,
        string targetEnvironment,
        int scriptCount);

    [LoggerMessage(
        EventId = 116401,
        Level = LogLevel.Warning,
        Message = "Metadata compatibility prevalidation state unavailable for package {PackageId} source {SourceEnvironment} target {TargetEnvironment}: {StateKind}.")]
    public static partial void StateUnavailable(
        ILogger logger,
        Guid packageId,
        string sourceEnvironment,
        string targetEnvironment,
        string stateKind);

    [LoggerMessage(
        EventId = 116402,
        Level = LogLevel.Information,
        Message = "Metadata compatibility prevalidation completed for package {PackageId} target {TargetEnvironment}: {Status}, findings={FindingCount}, uncoveredErrors={UncoveredErrorCount}, coveredErrors={CoveredErrorCount}, dependents={DependentCount}.")]
    public static partial void Completed(
        ILogger logger,
        Guid packageId,
        string targetEnvironment,
        MetadataCompatibilityStatus status,
        int findingCount,
        int uncoveredErrorCount,
        int coveredErrorCount,
        int dependentCount);
}
