// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin.TileOperations;

internal sealed partial class TileOperationExecutionCore
{
    internal string? TenantId { private get; init; }

    internal string? SchemaName { private get; init; }

    internal readonly record struct TilePublishObjectKeySpec
    {
        public string? ProviderKeyPrefix { get; init; }

        public string? PublishKeyPrefix { get; init; }

        public string? TenantId { get; init; }

        public string? SchemaName { get; init; }

        public string? ServiceId { get; init; }

        public int LayerId { get; init; }

        public string? TileMatrixSetId { get; init; }
    }

    private string? ResolveEffectiveTenantId(IServiceProvider serviceProvider, MetadataV2Object? resource)
        => FirstNonBlank(TenantId, serviceProvider.GetService<ITenantContext>()?.TenantId, resource?.Metadata.Tenant);

    private string? ResolveEffectiveSchemaName(IServiceProvider serviceProvider)
        => FirstNonBlank(SchemaName, serviceProvider.GetService<ISchemaContext>()?.CurrentSchema);

    internal static string? FirstNonBlank(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    internal static string BuildPublishObjectKey(TilePublishObjectKeySpec spec)
    {
        var serviceSegment = string.IsNullOrWhiteSpace(spec.ServiceId)
            ? "_"
            : SanitizeKeySegment(spec.ServiceId);
        var matrixSegment = string.IsNullOrWhiteSpace(spec.TileMatrixSetId)
            ? "WebMercatorQuad"
            : SanitizeKeySegment(spec.TileMatrixSetId);

        var segments = new List<string>(7);
        if (!string.IsNullOrWhiteSpace(spec.ProviderKeyPrefix))
        {
            segments.Add(spec.ProviderKeyPrefix.Trim('/'));
        }

        if (!string.IsNullOrWhiteSpace(spec.PublishKeyPrefix))
        {
            segments.Add(spec.PublishKeyPrefix.Trim('/'));
        }

        if (!string.IsNullOrWhiteSpace(spec.TenantId))
        {
            segments.Add($"t-{SanitizeKeySegment(spec.TenantId)}");
        }

        if (!string.IsNullOrWhiteSpace(spec.SchemaName))
        {
            segments.Add($"s-{SanitizeKeySegment(spec.SchemaName)}");
        }

        segments.Add(serviceSegment);
        segments.Add(spec.LayerId.ToString(CultureInfo.InvariantCulture));
        segments.Add($"{matrixSegment}.pmtiles");

        return string.Join('/', segments.Where(static segment => segment.Length > 0));
    }

    private static string SanitizeKeySegment(string value)
    {
        var trimmed = value.Trim();
        var builder = new StringBuilder(trimmed.Length);
        var modified = !string.Equals(trimmed, value, StringComparison.Ordinal);
        foreach (var ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append('_');
                modified = true;
            }
        }

        var normalized = builder.ToString().Trim('.');
        if (normalized.Length != builder.Length)
        {
            modified = true;
        }

        if (normalized.Length == 0)
        {
            normalized = "_";
            modified = true;
        }

        if (!modified)
        {
            return normalized;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();
        return $"{normalized}_{hash}";
    }
}
