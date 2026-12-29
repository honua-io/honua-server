// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public static partial class MigrationManifestTranslator
{
    private static MigrationManifestServiceIdentity BuildServiceIdentity(
        MigrationSourceInventoryArtifact inventory,
        string targetServiceName,
        GeoservicesImportTarget? target)
    {
        var (sourceServiceId, sourceQualifiedName, sourceFolderPath) = ExtractServiceSourceIdentity(inventory);
        var source = GeoservicesSourceService.FromUrl(inventory.Source.BaseUrl ?? string.Empty);
        if (MigrationSourceKinds.IsGeoServicesRest(inventory.SourceKind) && target is null &&
            (source is null || (sourceFolderPath is not null && !MetadataV2ServicePaths.IsFolderName(sourceFolderPath)) ||
             !MetadataV2ServicePaths.IsPublicName(source.PublicName, sourceFolderPath)))
            throw new ArgumentException("The source service path requires an explicit target folder/root and public-name mapping.", nameof(inventory));

        var stability = string.IsNullOrEmpty(sourceServiceId)
            ? MigrationManifestIdentityStabilities.Synthesized
            : string.Equals(sourceServiceId, targetServiceName, StringComparison.Ordinal)
                ? MigrationManifestIdentityStabilities.Preserved
                : MigrationManifestIdentityStabilities.Remapped;
        var reason = stability switch
        {
            MigrationManifestIdentityStabilities.Synthesized when target is not null =>
                "Source did not advertise a stable service identifier; the import plan assigns a target logical identity.",
            MigrationManifestIdentityStabilities.Synthesized =>
                "Source did not advertise a stable service identifier; Honua synthesized one from the source display name.",
            MigrationManifestIdentityStabilities.Remapped when target is not null =>
                "The import plan assigns a distinct target logical identity while preserving source provenance.",
            MigrationManifestIdentityStabilities.Remapped =>
                "Source service name contained characters that are not allowed in Honua service identifiers and was normalized.",
            _ => null
        };

        return new MigrationManifestServiceIdentity
        {
            SourceServiceId = string.IsNullOrEmpty(sourceServiceId) ? null : sourceServiceId,
            SourceQualifiedName = sourceQualifiedName,
            SourceFolderPath = sourceFolderPath,
            TargetServiceId = targetServiceName,
            TargetName = targetServiceName,
            TargetPublicName = target?.PublicName ?? source?.PublicName,
            ImportPlan = target?.ToPlan(inventory.Source.BaseUrl ?? string.Empty),
            TargetFolderPath = target is null ? sourceFolderPath : target.FolderName,
            IdentityStability = stability,
            IdentityRemapReason = reason
        };
    }

    private static MigrationManifestResourceIdentity BuildResourceIdentity(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource,
        MigrationManifestServiceIdentity serviceIdentity,
        string targetServiceName,
        string targetResourceId,
        string targetResourceName)
    {
        var sourceLayerId = ExtractResourceSourceLayerId(inventory, resource);
        var sourceQualifiedName = BuildResourceSourceQualifiedName(
            inventory,
            resource,
            serviceIdentity.SourceQualifiedName,
            sourceLayerId);

        var stability = string.IsNullOrEmpty(sourceLayerId)
            ? MigrationManifestIdentityStabilities.Synthesized
            : string.Equals(sourceLayerId, targetResourceName, StringComparison.Ordinal) &&
              string.Equals(resource.Name, targetResourceName, StringComparison.Ordinal)
                ? MigrationManifestIdentityStabilities.Preserved
                : MigrationManifestIdentityStabilities.Remapped;
        var reason = stability switch
        {
            MigrationManifestIdentityStabilities.Synthesized =>
                "Source did not advertise a stable layer identifier; Honua synthesized a deterministic target id.",
            MigrationManifestIdentityStabilities.Remapped =>
                "Source layer id or name was normalized to fit Honua identifier constraints or to avoid a collision in the target service.",
            _ => null
        };

        return new MigrationManifestResourceIdentity
        {
            SourceServiceId = serviceIdentity.SourceServiceId,
            SourceLayerId = string.IsNullOrEmpty(sourceLayerId) ? null : sourceLayerId,
            SourceQualifiedName = sourceQualifiedName,
            SourceFolderPath = serviceIdentity.SourceFolderPath,
            TargetServiceId = targetServiceName,
            TargetLayerId = targetResourceId,
            TargetName = targetResourceName,
            TargetFolderPath = serviceIdentity.TargetFolderPath,
            TargetPublicName = serviceIdentity.TargetPublicName,
            ImportPlan = serviceIdentity.ImportPlan,
            IdentityStability = stability,
            IdentityRemapReason = reason
        };
    }

    private static (string? SourceServiceId, string? SourceQualifiedName, string? SourceFolderPath) ExtractServiceSourceIdentity(
        MigrationSourceInventoryArtifact inventory)
    {
        if (MigrationSourceKinds.IsGeoServicesRest(inventory.SourceKind))
        {
            // Honua inventory uses container ids like "service:{serviceKey}" for GSR sources.
            var container = inventory.Containers
                .FirstOrDefault(static c => c.Id.StartsWith("service:", StringComparison.Ordinal));
            string? folderPath = null;
            if (!string.IsNullOrEmpty(inventory.Source.BaseUrl))
            {
                folderPath = ExtractGeoServicesFolderPath(inventory.Source.BaseUrl);
            }

            if (container is not null)
            {
                var serviceKey = container.Id["service:".Length..];
                var qualified = string.IsNullOrEmpty(folderPath)
                    ? serviceKey
                    : $"{folderPath}/{serviceKey}";
                return (serviceKey, qualified, folderPath);
            }
        }

        return (null, null, null);
    }

    private static string? ExtractResourceSourceLayerId(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource)
    {
        if (MigrationSourceKinds.IsGeoServicesRest(inventory.SourceKind))
        {
            // Honua inventory uses resource ids like "resource:{serviceName}:{kind}:{id}" for GSR sources.
            const string prefix = "resource:";
            if (resource.Id.StartsWith(prefix, StringComparison.Ordinal))
            {
                var remainder = resource.Id[prefix.Length..];
                var parts = remainder.Split(':');
                if (parts.Length >= 3)
                {
                    return parts[^1];
                }
            }
        }

        return null;
    }

    private static string? BuildResourceSourceQualifiedName(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource,
        string? serviceQualifiedName,
        string? sourceLayerId)
    {
        if (string.IsNullOrEmpty(serviceQualifiedName))
        {
            return null;
        }

        var leaf = !string.IsNullOrEmpty(sourceLayerId)
            ? sourceLayerId!
            : resource.Name;
        return string.IsNullOrEmpty(leaf)
            ? serviceQualifiedName
            : $"{serviceQualifiedName}/{leaf}";
    }

    private static string? ExtractGeoServicesFolderPath(string baseUrl)
        => GeoservicesSourceService.FromUrl(baseUrl)?.FolderPath;

    private static string[] BuildResourceExternalDependencyIds(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource)
    {
        var dependencyIds = resource.ExternalDependencyIds.AsEnumerable();
        if (string.Equals(inventory.SourceKind, "ogc-wfs", StringComparison.OrdinalIgnoreCase))
        {
            dependencyIds = dependencyIds.Concat(inventory.ExternalDependencies
                .Where(static dependency => IsOgcWfsEndpointDependency(dependency))
                .Select(static dependency => dependency.Id));
        }

        return Order(dependencyIds);
    }

    private static bool IsOgcWfsEndpointDependency(MigrationExternalDependency dependency)
        => string.Equals(dependency.Kind, "ogc-endpoint", StringComparison.OrdinalIgnoreCase) &&
           dependency.Metadata.TryGetValue("service", out var service) &&
           string.Equals(service, "WFS", StringComparison.OrdinalIgnoreCase);

    private static string? GetResourceMigrationMode(string sourceKind, MigrationInventoryResource resource)
    {
        if (string.Equals(sourceKind, "ogc-wfs", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(resource.Kind, "feature-type", StringComparison.OrdinalIgnoreCase))
        {
            return "feature-import";
        }

        if (string.Equals(sourceKind, "ogc-api-features", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(resource.Kind, "ogc-api-features-collection", StringComparison.OrdinalIgnoreCase))
        {
            return "feature-import";
        }

        if ((string.Equals(sourceKind, "ogc-wcs", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(sourceKind, "ogc-api-coverages", StringComparison.OrdinalIgnoreCase)) &&
            string.Equals(resource.Kind, "coverage", StringComparison.OrdinalIgnoreCase))
        {
            return "raster-coverage-import";
        }

        return null;
    }

    private static string? GetSourceProtocol(MigrationSourceInventoryArtifact inventory)
    {
        if (!string.IsNullOrWhiteSpace(inventory.Source.ServiceType))
        {
            return inventory.Source.ServiceType.Trim();
        }

        return inventory.SourceKind.ToLowerInvariant() switch
        {
            "ogc-wfs" => "WFS",
            "ogc-api-features" => "OGC API Features",
            "ogc-wms" => "WMS",
            "ogc-wmts" => "WMTS",
            "ogc-wcs" => "WCS",
            "ogc-api-coverages" => "OGC API Coverages",
            _ => null
        };
    }

    private static bool IsOgcRenderOnlySource(string sourceKind)
        => sourceKind.Equals("ogc-wms", StringComparison.OrdinalIgnoreCase) ||
           sourceKind.Equals("ogc-wmts", StringComparison.OrdinalIgnoreCase);

    private static string BuildFallbackCode(string sourceKind, string kind, string level)
        => $"{ToCodePart(sourceKind)}_{ToCodePart(kind)}_{ToCodePart(level)}";

    private static string BuildTargetId(string targetKind, string targetServiceName, string targetName)
        => $"target:{targetKind}:{targetServiceName}:{targetName}";

    private static string ToCodePart(string value)
        => CodeUnsafeCharacters().Replace(value.Trim(), "_").Trim('_').ToUpperInvariant();

    private const int MaxNormalizedNameLength = 64;

    private static string AllocateUniqueName(string candidate, string sourceId, HashSet<string> allocated)
    {
        if (allocated.Add(candidate))
        {
            return candidate;
        }

        var hash = ComputeShortSourceHash(sourceId);
        var disambiguated = AppendDisambiguator(candidate, hash);
        if (allocated.Add(disambiguated))
        {
            return disambiguated;
        }

        for (var ordinal = 2; ; ordinal++)
        {
            var suffix = $"{hash}-{ordinal.ToString(CultureInfo.InvariantCulture)}";
            var fallback = AppendDisambiguator(candidate, suffix);
            if (allocated.Add(fallback))
            {
                return fallback;
            }
        }
    }

    private static string AppendDisambiguator(string candidate, string suffix)
    {
        var maxPrefixLength = Math.Max(1, MaxNormalizedNameLength - suffix.Length - 1);
        var prefix = candidate.Length <= maxPrefixLength
            ? candidate
            : candidate[..maxPrefixLength].TrimEnd('-');
        return string.IsNullOrEmpty(prefix) ? suffix : $"{prefix}-{suffix}";
    }

    private static string ComputeShortSourceHash(string sourceId)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(sourceId), digest);
        return Convert.ToHexStringLower(digest[..4]);
    }

    private static string NormalizeName(string value, string fallback)
    {
        var normalized = NameUnsafeCharacters()
            .Replace(value.Trim(), "-")
            .Trim('-')
            .ToLowerInvariant();

        return string.IsNullOrWhiteSpace(normalized)
            ? fallback
            : normalized.Length <= MaxNormalizedNameLength
                ? normalized
                : normalized[..MaxNormalizedNameLength].TrimEnd('-');
    }

    private static string[] Order(IEnumerable<string> values)
        => values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();

    private static bool IsCompatible(string? level)
        => string.Equals(level, "compatible", StringComparison.OrdinalIgnoreCase);

    private static bool IsPartial(string? level)
        => string.Equals(level, "partial", StringComparison.OrdinalIgnoreCase);

    private static bool IsIncompatible(string? level)
        => string.Equals(level, "incompatible", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex CodeUnsafeCharacters();

    [GeneratedRegex("[^A-Za-z0-9_-]+")]
    private static partial Regex NameUnsafeCharacters();
}
