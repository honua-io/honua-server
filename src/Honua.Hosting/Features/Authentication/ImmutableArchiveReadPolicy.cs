// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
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
    // Set on an archive that holds only a part of the layer: the scope of a caller who may read all of it.
    public string? WholeLayerScope { get; init; }

    internal static ImmutableArchive Unscoped(MetadataV2Object resource) => new(resource, null);
}

// Query is the layer state the build must read with on every feature read; ReadScope fingerprints it.
internal sealed record ArchiveBuildScope(FeatureQuery? Query, string? ReadScope)
{
    // Identifies the same filter and fields as ReadScope, but is also set when they have no lasting scope.
    public string? Rules { get; init; }

    internal static readonly ArchiveBuildScope None = new(null, null);
}

// Archives built once for every reader cannot apply a request-specific read policy, so a caller whose
// current policy filters rows or masks fields beyond what the archive was built with is refused the bytes.
internal static class ImmutableArchiveReadPolicy
{
    internal const string RefusalMessage = "This archive cannot satisfy the current read policy.";
    internal const string ReadScopeMetadataKey = "readScope";
    internal const string WholeLayerScopeMetadataKey = "wholeLayerScope";

    private static readonly string UnrestrictedScope = Fingerprint(new FeatureQuery());

    private static readonly string[] ClockFunctions = ["CURRENT_DATE", "CURRENT_TIME", "LOCALTIME", "NOW(", "TRANSACTION_TIMESTAMP(", "STATEMENT_TIMESTAMP(", "CLOCK_TIMESTAMP("];

    // Capture before the build reads features and pass Query to every read, so the archive holds exactly
    // the rows and fields its fingerprint describes even if the layer changes during the build.
    [RequiresPublishedLayerScope]
    internal static Task<ArchiveBuildScope> CaptureBuildScopeAsync(
        IServiceProvider services, MetadataV2Object? resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        var layerPolicy = new LayerReadSecurityResolver(
            services.GetService<IMetadataV2GraphProvider>(), services.GetService<IFilterExpressionService>(), null, null);
        return CaptureScopeAsync(layerPolicy, resource, cancellationToken);
    }

    // The scope of the caller whose rights the current job holds: the layer's own state and the caller's row rules and field masks.
    [RequiresPublishedLayerScope]
    internal static Task<ArchiveBuildScope> CaptureJobCallerScopeAsync(
        IServiceProvider services, MetadataV2Object resource, CancellationToken cancellationToken)
        => CaptureScopeAsync(LayerReadSecurityResolver.FromServices(services), resource, cancellationToken);

    [RequiresPublishedLayerScope]
    private static async Task<ArchiveBuildScope> CaptureScopeAsync(
        LayerReadSecurityResolver buildPolicy, MetadataV2Object? resource, CancellationToken cancellationToken)
    {
        if (resource is null)
        {
            return ArchiveBuildScope.None;
        }

        var query = await buildPolicy.ApplyAsync(resource, new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        var withheld = query with { EnforcedMaskedFields = WithheldByArchive(resource, query.EnforcedMaskedFields) };
        var rules = Fingerprint(withheld);
        // A filter that reads the clock selects different rows later than at the build, so it has no lasting scope.
        if (query.EnforcedSqlFilter is { } filter &&
            ClockFunctions.Any(function => filter.Sql.Contains(function, StringComparison.OrdinalIgnoreCase)))
        {
            return new ArchiveBuildScope(query, null) { Rules = rules };
        }

        return new ArchiveBuildScope(query, rules) { Rules = rules };
    }

    // Tiles always carry the object id, so an archive never withholds it even when the schema hides it.
    private static ImmutableArray<string>? WithheldByArchive(MetadataV2Object resource, ImmutableArray<string>? masked)
    {
        string?[] carried = [FieldNames.ObjectId, resource.FindPrimaryIdField()?.Name];
        return masked?.RemoveAll(field => carried.Contains(field, StringComparer.OrdinalIgnoreCase));
    }

    internal static ImmutableDictionary<string, string> StampReadScope(
        ImmutableDictionary<string, string> metadata, string? readScope)
        => Stamp(metadata, (ReadScopeMetadataKey, readScope));

    internal static ImmutableDictionary<string, string> StampWholeLayerScope(
        ImmutableDictionary<string, string> metadata, string? wholeLayerScope)
        => Stamp(metadata, (WholeLayerScopeMetadataKey, wholeLayerScope));

    private static ImmutableDictionary<string, string> Stamp(
        ImmutableDictionary<string, string> metadata, (string Key, string? Scope) stamp)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return stamp.Scope is null ? metadata : metadata.SetItem(stamp.Key, stamp.Scope);
    }

    // Storage providers may change the key's case. Two spellings of the key leave the scope unknown.
    internal static string? ReadScope(IEnumerable<KeyValuePair<string, string>> metadata)
        => ReadStamp(metadata, ReadScopeMetadataKey);

    internal static string? WholeLayerScope(IEnumerable<KeyValuePair<string, string>> metadata)
        => ReadStamp(metadata, WholeLayerScopeMetadataKey);

    private static string? ReadStamp(IEnumerable<KeyValuePair<string, string>> metadata, string key)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var values = metadata
            .Where(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .ToList();
        return values is [{ Length: > 0 } value] ? value : null;
    }

    [RequiresPublishedLayerScope]
    internal static async Task<bool> AllowsCallerAsync(
        HttpContext context, ImmutableArchive archive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(archive);

        var services = context.RequestServices;
        var callerPolicy = new LayerReadSecurityResolver(
            services.GetService<IMetadataV2GraphProvider>(),
            services.GetRequiredService<IFilterExpressionService>(),
            services.GetRequiredService<IRowLevelSecurityFilterSource>(),
            services.GetRequiredService<IFieldMaskSource>());
        var query = await callerPolicy.ApplyAsync(archive.Resource, new FeatureQuery(), cancellationToken).ConfigureAwait(false);
        var callerScope = Fingerprint(query);
        return string.Equals(callerScope, archive.ReadScope ?? UnrestrictedScope, StringComparison.Ordinal)
            || string.Equals(callerScope, archive.WholeLayerScope, StringComparison.Ordinal);
    }

    [RequiresPublishedLayerScope]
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
