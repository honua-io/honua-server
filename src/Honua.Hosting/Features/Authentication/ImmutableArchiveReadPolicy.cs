// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Authentication;

// ReadScope fingerprints the row filter and withheld fields the archive was built with. Without one
// the archive is treated as built unrestricted.
internal sealed record ImmutableArchive(MetadataV2Object Resource, string? ReadScope)
{
    internal static ImmutableArchive Unscoped(MetadataV2Object resource) => new(resource, null);
}

// Archives built once for every reader cannot apply a request-specific read policy, so a caller whose
// current policy filters rows or masks fields beyond what the archive was built with is refused the bytes.
internal static class ImmutableArchiveReadPolicy
{
    internal const string RefusalMessage = "This archive cannot satisfy the current read policy.";
    internal const string ReadScopeMetadataKey = "readScope";

    private static readonly string UnrestrictedScope = Fingerprint(new FeatureQuery());

    private static readonly string[] ClockFunctions = ["CURRENT_DATE", "CURRENT_TIME", "LOCALTIME", "NOW(", "TRANSACTION_TIMESTAMP(", "STATEMENT_TIMESTAMP(", "CLOCK_TIMESTAMP("];

    // Record before the build reads features: a policy change during the build then refuses the archive
    // instead of vouching for bytes it does not describe.
    internal static async Task<string?> RecordBuildScopeAsync(
        IServiceProvider services, MetadataV2Object? resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (resource is null)
        {
            return null;
        }

        var buildPolicy = new LayerReadSecurityResolver(null, services.GetService<IFilterExpressionService>(), null, null);
        var query = await buildPolicy.ApplyAsync(resource, new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        // A filter that reads the clock selects different rows later than at the build, so it has no lasting scope.
        if (query.EnforcedSqlFilter is { } filter &&
            ClockFunctions.Any(function => filter.Sql.Contains(function, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return Fingerprint(query with { EnforcedMaskedFields = WithheldByArchive(resource, query.EnforcedMaskedFields) });
    }

    // Tiles always carry the object id, so an archive never withholds it even when the schema hides it.
    private static ImmutableArray<string>? WithheldByArchive(MetadataV2Object resource, ImmutableArray<string>? masked)
    {
        string?[] carried = [FieldNames.ObjectId, resource.FindPrimaryIdField()?.Name];
        return masked?.RemoveAll(field => carried.Contains(field, StringComparer.OrdinalIgnoreCase));
    }

    internal static ImmutableDictionary<string, string> StampReadScope(
        ImmutableDictionary<string, string> metadata, string? readScope)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return readScope is null ? metadata : metadata.SetItem(ReadScopeMetadataKey, readScope);
    }

    // Storage providers may change the key's case. Two spellings of the key leave the scope unknown.
    internal static string? ReadScope(IEnumerable<KeyValuePair<string, string>> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var values = metadata
            .Where(pair => string.Equals(pair.Key, ReadScopeMetadataKey, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .ToList();
        return values is [{ Length: > 0 } value] ? value : null;
    }

    internal static async Task<bool> AllowsCallerAsync(
        HttpContext context, ImmutableArchive archive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(archive);

        var services = context.RequestServices;
        var callerPolicy = new LayerReadSecurityResolver(
            null,
            services.GetRequiredService<IFilterExpressionService>(),
            services.GetRequiredService<IRowLevelSecurityFilterSource>(),
            services.GetRequiredService<IFieldMaskSource>());
        var query = await callerPolicy.ApplyAsync(archive.Resource, new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        return string.Equals(Fingerprint(query), archive.ReadScope ?? UnrestrictedScope, StringComparison.Ordinal);
    }

    internal static async Task<IResult?> RequireReadScopeAsync(
        HttpContext context, ImmutableArchive archive, CancellationToken cancellationToken)
        => await AllowsCallerAsync(context, archive, cancellationToken).ConfigureAwait(false)
            ? null
            : StandardErrorHelpers.CreateForbidden(context, RefusalMessage);

    // A URL that bypasses the server is handed to callers the server never sees, so any row filter
    // or field mask policy naming the layer, for any role, rules it out.
    internal static async Task<bool> AnyPolicyTargetsLayerAsync(
        IServiceProvider services, string layerName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);

        IReadOnlyList<RlsPolicy> rowPolicies = services.GetService<IRlsPolicyStore>() is { } rows
            ? await rows.ListPoliciesAsync(cancellationToken).ConfigureAwait(false)
            : [];
        IReadOnlyList<FieldMaskPolicy> maskPolicies = services.GetService<IFieldMaskPolicyStore>() is { } masks
            ? await masks.ListPoliciesAsync(cancellationToken).ConfigureAwait(false)
            : [];
        return rowPolicies.Select(static policy => policy.Layer)
            .Concat(maskPolicies.Select(static policy => policy.Layer))
            .Any(layer => layer == "*" || string.Equals(layer, layerName, StringComparison.OrdinalIgnoreCase));
    }

    private static string Fingerprint(FeatureQuery query)
    {
        var text = new StringBuilder();
        var filter = query.EnforcedSqlFilter;
        AppendValue(text, filter?.Sql);
        AppendValue(text, filter?.Parameters);
        ImmutableArray<string> masked = query.EnforcedMaskedFields is { IsDefault: false } fields ? fields : [];
        var withheld = masked
            .Select(field => field.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        AppendValue(text, withheld);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string? RoundTripText(object value) => value switch
    {
        DateTime instant => instant.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset instant => instant.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("O", CultureInfo.InvariantCulture),
        TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    // Length-prefixed and typed, so no two different filters or field sets share a fingerprint.
    private static void AppendValue(StringBuilder text, object? value)
    {
        switch (value)
        {
            case null:
                text.Append("-1:");
                break;
            case string literal:
                text.Append(literal.Length).Append(':').Append(literal);
                break;
            case IEnumerable items:
                text.Append('[');
                foreach (var item in items)
                {
                    AppendValue(text, item);
                }
                text.Append(']');
                break;
            default:
                AppendValue(text, value.GetType().FullName);
                AppendValue(text, RoundTripText(value));
                break;
        }
    }
}
