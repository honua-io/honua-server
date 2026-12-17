// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Operations;

internal static class StylePresetPinResolver
{
    private const int ShortDigestLength = 12;

    public static async Task<StylePresetTargetPin> ResolveAsync(
        IServiceProvider services,
        OperationRequest request,
        CancellationToken cancellationToken)
    {
        var target = await ResolveLayerTargetAsync(services, request, cancellationToken).ConfigureAwait(false);
        var styleId = RequiredParameter(request, "styleId");
        var before = await ResolveBeforeStateAsync(services, target.StorageLayerId, cancellationToken).ConfigureAwait(false);
        var after = await ResolveAfterStateAsync(services, new AfterStyleQuery(styleId, before.OwnVersion), cancellationToken)
            .ConfigureAwait(false);

        return target with
        {
            BeforeStyleFingerprint = before.Fingerprint,
            AfterStyleFingerprint = after?.Fingerprint,
            BeforeLayerStyleVersion = before.OwnVersion,
            BeforeStyleSummary = before.Summary,
            AfterStyleSummary = after?.Summary,
            ApplyModeSummary = after?.ApplyMode,
        };
    }

    internal static async Task<StylePresetTargetPin> ResolveLayerTargetAsync(
        IServiceProvider services,
        OperationRequest request,
        CancellationToken cancellationToken)
    {
        var snapshot = await services.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var serviceId = RequiredParameter(request, "serviceId");
        if (!snapshot.Index.ServicesById.ContainsKey(serviceId))
        {
            throw new ArgumentException("The published service does not exist.", nameof(request));
        }

        if (!int.TryParse(RequiredParameter(request, "serviceLayerIndex"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var serviceLayerIndex))
        {
            throw new ArgumentException("The service layer index must be a 32-bit integer.", nameof(request));
        }

        var publication = snapshot.FindPublicationByLayerIndex(serviceId, serviceLayerIndex);
        if (publication is null || !snapshot.IsRoutable(publication))
        {
            throw new ArgumentException("The published layer is not routable.", nameof(request));
        }

        var resource = snapshot.ResolveResource(publication)!;
        var binding = snapshot.ResolveStorageBinding(publication);
        var storageLayerId = binding?.StorageLayerId
            ?? throw new ArgumentException("The published layer has no storage binding.", nameof(request));
        return new StylePresetTargetPin
        {
            PublicationId = publication.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = binding!.Metadata.Id,
            StorageLayerId = storageLayerId,
        };
    }

    internal static string RequiredParameter(OperationRequest request, string name)
        => request.Parameters.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"Required operation parameter '{name}' is missing.");

    private static async Task<BeforeStyleSnapshot> ResolveBeforeStateAsync(
        IServiceProvider services,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        var catalog = services.GetRequiredService<IStyleCatalog>();
        var boundStyles = await catalog.GetStylesForLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false) ?? [];
        var primary = boundStyles.Count > 0 ? boundStyles[0] : null;
        var projection = services.GetService<IOgcStyleProjection>();
        var ownRevision = projection is not null
            ? await projection.GetLayerStyleRevisionAsync(storageLayerId, cancellationToken).ConfigureAwait(false)
            : null;

        var primaryDocHash = Sha256Hex(primary?.MapLibreStyleJson);
        var ownDocHash = Sha256Hex(ownRevision?.MapLibreStyleJson);
        var fingerprint = HashFields(
            "before-v1",
            primary?.StyleId,
            primary?.StyleVersion.ToString(CultureInfo.InvariantCulture),
            primaryDocHash,
            ownRevision?.Version.ToString(CultureInfo.InvariantCulture),
            ownDocHash);

        var summary = DescribeBeforeStyle(primary, ownRevision);
        return new BeforeStyleSnapshot(fingerprint, ownRevision?.Version, summary);
    }

    private static async Task<AfterStyleSnapshot?> ResolveAfterStateAsync(
        IServiceProvider services,
        AfterStyleQuery query,
        CancellationToken cancellationToken)
    {
        var catalog = services.GetRequiredService<IStyleCatalog>();
        var catalogStyle = await catalog.GetStyleAsync(query.StyleId, cancellationToken).ConfigureAwait(false);
        if (catalogStyle is not null)
        {
            return BuildCatalogAfterSnapshot(catalogStyle);
        }

        var projection = services.GetService<IOgcStyleProjection>();
        return projection is null
            ? null
            : await BuildOgcAfterSnapshotAsync(projection, query, cancellationToken).ConfigureAwait(false);
    }

    private static AfterStyleSnapshot BuildCatalogAfterSnapshot(StyleCatalogRecord catalogStyle)
    {
        var docHash = Sha256Hex(catalogStyle.MapLibreStyleJson);
        var fingerprint = HashFields("after-v1", "catalog", catalogStyle.StyleId,
            catalogStyle.StyleVersion.ToString(CultureInfo.InvariantCulture), docHash);
        var summary = FormatStyleLabel(new StyleLabelDescriptor
        {
            Kind = "catalog style",
            StyleId = catalogStyle.StyleId,
            Version = catalogStyle.StyleVersion,
            Title = catalogStyle.Title,
            DocHash = docHash,
            MapLibreJson = catalogStyle.MapLibreStyleJson,
        });
        return new AfterStyleSnapshot(fingerprint, summary, "bind catalog style as primary");
    }

    private static async Task<AfterStyleSnapshot?> BuildOgcAfterSnapshotAsync(
        IOgcStyleProjection projection,
        AfterStyleQuery query,
        CancellationToken cancellationToken)
    {
        var metadata = await projection.GetStyleMetadataAsync(query.StyleId, cancellationToken).ConfigureAwait(false);
        var stylesheet = await projection.GetPublishedStylesheetAsync(query.StyleId, OgcStyleEncoding.GlStyle, cancellationToken)
            .ConfigureAwait(false);
        if (stylesheet is null && metadata is null)
        {
            return null;
        }

        var document = stylesheet?.CanonicalMapLibreJson ?? stylesheet?.Content;
        var version = metadata?.VersionNumber() ?? stylesheet?.StoredVersion ?? 0;
        var mode = stylesheet is not null ? "layer-copy" : "ogc-metadata";
        var docHash = Sha256Hex(document);
        var fingerprint = HashFields("after-v1", mode, query.StyleId, version.ToString(CultureInfo.InvariantCulture), docHash);
        var summary = FormatStyleLabel(new StyleLabelDescriptor
        {
            Kind = "copied style",
            StyleId = query.StyleId,
            Version = version,
            Title = metadata?.Title,
            DocHash = docHash,
            MapLibreJson = document,
        });
        var applyMode = query.TargetLayerVersion is { } rev
            ? $"copy stylesheet to layer at revision {rev.ToString(CultureInfo.InvariantCulture)}"
            : "copy stylesheet to layer";
        return new AfterStyleSnapshot(fingerprint, summary, applyMode);
    }

    private static string DescribeBeforeStyle(StyleCatalogRecord? primary, OgcLayerStyleRevision? ownRevision)
    {
        if (primary is not null)
        {
            return FormatStyleLabel(new StyleLabelDescriptor
            {
                Kind = "catalog style",
                StyleId = primary.StyleId,
                Version = primary.StyleVersion,
                Title = primary.Title,
                DocHash = Sha256Hex(primary.MapLibreStyleJson),
                MapLibreJson = primary.MapLibreStyleJson,
            });
        }

        if (ownRevision is not null && !string.IsNullOrWhiteSpace(ownRevision.MapLibreStyleJson))
        {
            var paint = SummarizeMapLibreDocument(ownRevision.MapLibreStyleJson);
            var suffix = paint is null ? string.Empty : $" ({paint})";
            return $"layer style v{ownRevision.Version.ToString(CultureInfo.InvariantCulture)} [sha256:{ShortHash(Sha256Hex(ownRevision.MapLibreStyleJson))}]{suffix}";
        }

        return ownRevision is { Version: > 0 }
            ? $"layer default v{ownRevision.Version.ToString(CultureInfo.InvariantCulture)}"
            : "layer default (no saved style)";
    }

    private static string FormatStyleLabel(StyleLabelDescriptor label)
    {
        var builder = new StringBuilder();
        builder.Append(label.Kind).Append(" '").Append(label.StyleId).Append("' v").Append(label.Version.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(label.Title) && !string.Equals(label.Title, label.StyleId, StringComparison.Ordinal))
        {
            builder.Append(" (\"").Append(label.Title.Trim()).Append("\")");
        }
        if (!string.IsNullOrEmpty(label.DocHash))
        {
            builder.Append(" [sha256:").Append(ShortHash(label.DocHash)).Append(']');
        }
        if (SummarizeMapLibreDocument(label.MapLibreJson) is { } paint)
        {
            builder.Append(" — ").Append(paint);
        }

        return builder.ToString();
    }

    internal static string? SummarizeMapLibreDocument(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("layers", out var layers)
                || layers.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return FormatMapLibreLayerSummary(layers);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string FormatMapLibreLayerSummary(JsonElement layers)
    {
        var count = layers.GetArrayLength();
        if (count == 0)
        {
            return "0 style layers";
        }

        var parts = new List<string>(Math.Min(count, 3));
        foreach (var layer in layers.EnumerateArray().Take(3))
        {
            parts.Add(DescribeMapLibreLayer(layer));
        }

        var suffix = count > 3 ? $", +{count - 3} more" : string.Empty;
        var noun = count == 1 ? "layer" : "layers";
        return $"{count.ToString(CultureInfo.InvariantCulture)} {noun}: {string.Join(", ", parts)}{suffix}";
    }

    private static string DescribeMapLibreLayer(JsonElement layer)
    {
        if (layer.ValueKind != JsonValueKind.Object)
        {
            return "layer";
        }

        var type = layer.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
            ? typeProp.GetString() ?? "layer"
            : "layer";
        if (!layer.TryGetProperty("paint", out var paint) || paint.ValueKind != JsonValueKind.Object)
        {
            return type;
        }

        var color = FirstPaintColor(paint);
        return color is null ? type : $"{type} {color}";
    }

    private static string? FirstPaintColor(JsonElement paint)
    {
        foreach (var property in paint.EnumerateObject())
        {
            if (property.Name.EndsWith("-color", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(property.Value.GetString()))
            {
                return property.Value.GetString()!.Trim();
            }
        }

        return null;
    }

    private static string Sha256Hex(string? content)
        => string.IsNullOrEmpty(content)
            ? string.Empty
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static string ShortHash(string hash)
        => hash.Length <= ShortDigestLength ? hash : hash[..ShortDigestLength];

    private static string HashFields(params string?[] fields)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var field in fields)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(field ?? string.Empty));
            hash.AppendData([0]);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private sealed record BeforeStyleSnapshot(string Fingerprint, int? OwnVersion, string Summary);
    private sealed record AfterStyleQuery(string StyleId, int? TargetLayerVersion);
    private sealed record AfterStyleSnapshot(string Fingerprint, string Summary, string ApplyMode);
    private sealed record StyleLabelDescriptor
    {
        public required string Kind { get; init; }
        public required string StyleId { get; init; }
        public required int Version { get; init; }
        public string? Title { get; init; }
        public required string DocHash { get; init; }
        public string? MapLibreJson { get; init; }
    }
}
