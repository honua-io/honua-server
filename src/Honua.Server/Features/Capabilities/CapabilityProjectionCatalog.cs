// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Capabilities;
using Honua.Server.Features.Capabilities.Models;

namespace Honua.Server.Features.Capabilities;

internal sealed class CapabilityProjectionCatalog
{
    internal const string ResourceName = "Honua.Server.Capabilities.capability-projection.v1.json";

    private static readonly CapabilityManifestCertification NotRequiredCertification = new()
    {
        Required = false,
        MinProvingTests = 0,
        MinSecurityTests = 0,
        ExpectedCiteSuites = [],
        ExpectedParityServices = [],
        RequiredInteropPairs = []
    };

    private static readonly string[] FormatDirectionPrefixes =
    [
        CapabilityRegistry.DataFormatIdPrefix + "read.",
        CapabilityRegistry.DataFormatIdPrefix + "write.",
    ];

    private readonly Dictionary<string, CapabilityProjectionEntry> _capabilitiesByKey;
    private readonly Dictionary<string, ManifestProjectionEntry> _manifestEntriesById;

    public CapabilityProjectionCatalog()
        : this(LoadEmbeddedDocument())
    {
    }

    private CapabilityProjectionCatalog(CapabilityProjectionDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Capabilities.Length == 0)
        {
            throw new InvalidOperationException("Capability projection document contains no capabilities.");
        }

        if (document.ManifestProjection.Length == 0)
        {
            throw new InvalidOperationException("Capability projection document contains no manifestProjection entries.");
        }

        SchemaVersion = document.SchemaVersion;
        Generator = document.Generator;
        Capabilities = document.Capabilities;
        ManifestEntries = document.ManifestProjection;
        _capabilitiesByKey = document.Capabilities.ToDictionary(static entry => entry.Key, StringComparer.Ordinal);
        _manifestEntriesById = document.ManifestProjection.ToDictionary(static entry => entry.ManifestId, StringComparer.Ordinal);
    }

    public string SchemaVersion { get; }

    public string Generator { get; }

    public IReadOnlyList<CapabilityProjectionEntry> Capabilities { get; }

    public IReadOnlyList<ManifestProjectionEntry> ManifestEntries { get; }

    internal static Stream OpenEmbeddedStream()
        => Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded capability projection '{ResourceName}' was not found.");

    public CapabilityManifestProjectionInfo ToDocumentInfo() => new()
    {
        SchemaVersion = SchemaVersion,
        Generator = Generator,
        CapabilityCount = Capabilities.Count,
        ManifestCount = ManifestEntries.Count
    };

    public ManifestProjectionEntry? FindManifestEntry(string manifestId)
        => _manifestEntriesById.GetValueOrDefault(manifestId);

    public CapabilityProjectionEntry? FindCapability(string capabilityKey)
        => _capabilitiesByKey.GetValueOrDefault(capabilityKey);

    public CapabilityManifestCapability[] ApplyAll(CapabilityManifestCapability[] capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var projected = new CapabilityManifestCapability[capabilities.Length];
        for (var i = 0; i < capabilities.Length; i++)
        {
            projected[i] = ApplyTo(capabilities[i]);
        }

        return projected;
    }

    public CapabilityManifestCapability ApplyTo(CapabilityManifestCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        if (_manifestEntriesById.TryGetValue(capability.Id, out var manifestEntry))
        {
            var linked = manifestEntry.CapabilityKey is not null
                ? _capabilitiesByKey.GetValueOrDefault(manifestEntry.CapabilityKey)
                : null;
            return capability with
            {
                CapabilityKey = manifestEntry.CapabilityKey,
                ReleaseMaturity = manifestEntry.ReleaseMaturity,
                Certification = ToManifestCertification(linked?.CertificationPolicy)
            };
        }

        var directCapability = ResolveCapabilityFallback(capability);
        if (directCapability is not null)
        {
            return capability with
            {
                CapabilityKey = directCapability.Key,
                ReleaseMaturity = directCapability.ReleaseMaturity,
                Certification = ToManifestCertification(directCapability.CertificationPolicy)
            };
        }

        return capability with
        {
            ReleaseMaturity = ToReleaseMaturity(capability.Lifecycle),
            Certification = NotRequiredCertification
        };
    }

    private static string ToReleaseMaturity(string lifecycle)
        => string.Equals(lifecycle, "implemented", StringComparison.Ordinal) ? "ga" : lifecycle;

    private static string? FormatKeyOfDirection(string capabilityId)
    {
        foreach (var directionPrefix in FormatDirectionPrefixes)
        {
            if (capabilityId.StartsWith(directionPrefix, StringComparison.Ordinal))
            {
                return CapabilityRegistry.DataFormatIdPrefix + capabilityId[directionPrefix.Length..];
            }
        }

        return null;
    }

    private CapabilityProjectionEntry? ResolveCapabilityFallback(CapabilityManifestCapability capability)
    {
        if (_capabilitiesByKey.TryGetValue(capability.Id, out var byId))
        {
            return byId;
        }

        if (FormatKeyOfDirection(capability.Id) is { } formatKey
            && _capabilitiesByKey.TryGetValue(formatKey, out var byFormat))
        {
            return byFormat;
        }

        if (!string.IsNullOrWhiteSpace(capability.EntitlementKey)
            && _capabilitiesByKey.TryGetValue(capability.EntitlementKey, out var byEntitlement))
        {
            return byEntitlement;
        }

        return null;
    }

    private static CapabilityManifestCertification ToManifestCertification(CapabilityCertificationPolicy? policy)
        => policy is null
            ? NotRequiredCertification
            : new CapabilityManifestCertification
            {
                Required = policy.Required,
                MinProvingTests = policy.MinProvingTests,
                MinSecurityTests = policy.MinSecurityTests,
                ExpectedCiteSuites = policy.ExpectedCiteSuites,
                ExpectedParityServices = policy.ExpectedParityServices,
                RequiredInteropPairs = policy.RequiredInteropPairs
            };

    private static CapabilityProjectionDocument LoadEmbeddedDocument()
    {
        using var stream = OpenEmbeddedStream();
        return JsonSerializer.Deserialize(stream, CapabilityProjectionJsonContext.Default.CapabilityProjectionDocument)
            ?? throw new InvalidOperationException("Unable to deserialize embedded capability projection.");
    }
}

internal sealed class CapabilityProjectionDocument
{
    public string SchemaVersion { get; init; } = string.Empty;

    public string Generator { get; init; } = string.Empty;

    public CapabilityProjectionEntry[] Capabilities { get; init; } = [];

    public ManifestProjectionEntry[] ManifestProjection { get; init; } = [];
}

internal sealed class CapabilityProjectionEntry
{
    public string Key { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    public string Edition { get; init; } = string.Empty;

    public string ReleaseMaturity { get; init; } = string.Empty;

    public string? NoSurfaceReasonCode { get; init; }

    public CapabilityCertificationPolicy? CertificationPolicy { get; init; }
}

internal sealed class CapabilityCertificationPolicy
{
    public bool Required { get; init; }

    public int MinProvingTests { get; init; }

    public int MinSecurityTests { get; init; }

    public string[] ExpectedCiteSuites { get; init; } = [];

    public string[] ExpectedParityServices { get; init; } = [];

    public string[] RequiredInteropPairs { get; init; } = [];
}

internal sealed class ManifestProjectionEntry
{
    public string ManifestId { get; init; } = string.Empty;

    public string? CapabilityKey { get; init; }

    public string Resolution { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public string RegistryMaturity { get; init; } = string.Empty;

    public string ReleaseMaturity { get; init; } = string.Empty;

    public bool OptInRequired { get; init; }

    public string ImplementationStatus { get; init; } = string.Empty;

    public bool CertificationRequired { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CapabilityProjectionDocument))]
internal sealed partial class CapabilityProjectionJsonContext : JsonSerializerContext
{
}
