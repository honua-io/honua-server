// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private const int MaxRestoreRowsPerRequest = 1000;

    private static async Task<DifferencesGateResult> AuthorizeDifferencesRequestAsync(
        RouteVersionCall call,
        CancellationToken cancellationToken)
    {
        var resourceValidator = call.Context.RequestServices.GetRequiredService<IResourceValidator>();
        var versionManager = call.Context.RequestServices.GetRequiredService<IVersionManager>();
        var serviceValidation = await ValidateReadableServiceAsync(call.ServiceId, call.Context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (!serviceValidation.IsValid)
        {
            return new DifferencesGateResult { Error = serviceValidation.ErrorResult };
        }

        var entitlementGate = LicenseGate.RequireEntitlement(call.Context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return new DifferencesGateResult { Error = entitlementGate };
        }

        if (!versionManager.SupportsVersioning)
        {
            return new DifferencesGateResult
            {
                Error = StandardErrorHelpers.CreateNotImplemented(
                    call.Context,
                    "Branch versioning is not supported by the configured data provider.",
                    ["Branch versioning requires a PostgreSQL/PostGIS feature provider."]),
            };
        }

        return await ResolveDifferencesTargetAsync(call, serviceValidation.Service!, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DifferencesGateResult> ResolveDifferencesTargetAsync(
        RouteVersionCall call,
        MetadataV2Service service,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(call.VersionGuid, out var versionId))
        {
            return new DifferencesGateResult { Error = StandardErrorHelpers.CreateBadRequest(call.Context, "versionGuid is not a valid GUID.") };
        }

        var versionError = await ValidateDifferencesVersionAsync(call, service.Metadata.Id, versionId).ConfigureAwait(false);
        if (versionError is not null)
        {
            return new DifferencesGateResult { Error = versionError };
        }

        var (values, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(call.Context.Request, cancellationToken)
            .ConfigureAwait(false);
        if (values is null)
        {
            return new DifferencesGateResult
            {
                Error = GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedType)
                    ? GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(call.Context, receivedType)
                    : StandardErrorHelpers.CreateBadRequest(call.Context, "Invalid request body.", [readError ?? "Invalid request body."]),
            };
        }

        return new DifferencesGateResult { Service = service, VersionId = versionId, Values = values };
    }

    private static async Task<IResult?> ValidateDifferencesVersionAsync(RouteVersionCall call, string canonicalServiceId, Guid versionId)
    {
        if (versionId == DefaultVersionId)
        {
            return null;
        }

        var versionManager = call.Context.RequestServices.GetRequiredService<IVersionManager>();
        var version = await FindVisibleVersionAsync(
            versionManager, versionId, new VersionLookupScope(call.Context, canonicalServiceId)).ConfigureAwait(false);
        if (version is null)
        {
            return StandardErrorHelpers.CreateNotFound(call.Context, $"Version '{call.VersionGuid}' was not found.");
        }

        if (version.Value.Access is VersionAccess.Private or VersionAccess.Protected
            && !VersionAccessPolicy.CanManageVersion(version.Value, call.Context.User?.Identity?.Name,
                ServiceDataEditorAuthorization.IsAdminPrincipal(call.Context)))
        {
            return StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        return null;
    }

    private static (VersionDifferencesRequest Request, IResult? Error) ParseDifferencesRequest(
        HttpContext context,
        Guid versionId,
        IReadOnlyDictionary<string, StringValues> values)
    {
        var moment = ParseOptionalNonNegativeLong(values, "moment");
        if (moment.Error is not null)
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, moment.Error));
        }

        var offset = ParseOptionalBoundedInt(values, "resultOffset", new IntBounds(0, 0, int.MaxValue));
        if (offset.Error is not null)
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, offset.Error));
        }

        var limit = ParseOptionalBoundedInt(values, "resultRecordCount", new IntBounds(DefaultDifferencesPageSize, 1, MaxDifferencesPageSize));
        if (limit.Error is not null)
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, limit.Error));
        }

        var layers = ParseOptionalLayerIds(values);
        if (layers.Error is not null)
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, layers.Error));
        }

        var diffTypes = ParseDifferenceTypes(values);
        if (diffTypes.Error is not null)
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, diffTypes.Error));
        }

        return (new VersionDifferencesRequest
        {
            VersionId = versionId,
            FromMoment = moment.Value,
            LayerIds = layers.Value,
            DifferenceTypes = diffTypes.Value,
            Offset = offset.Value,
            Limit = limit.Value,
        }, null);
    }

    private static (VersionRestoreRowsRequest Request, IResult? Error) ParseRestoreRowsRequest(
        HttpContext context,
        RestoreParseInput input)
    {
        var moment = ParseOptionalNonNegativeLong(input.Values, "moment");
        if (moment.Error is not null)
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, moment.Error));
        }

        var raw = GeoServicesRequestValueHelpers.GetValueString(input.Values, "rows");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (default, StandardErrorHelpers.CreateBadRequest(
                context, "rows parameter is required.", ["Provide a JSON array of { layerId, objectId } objects."]));
        }

        var (rows, parseError) = ParseRowTargets(raw);
        if (parseError is not null)
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, parseError));
        }

        return (new VersionRestoreRowsRequest
        {
            VersionId = input.VersionId,
            Rows = rows!,
            Moment = moment.Value,
            CallerOwner = input.Owner,
        }, null);
    }

    private static (IReadOnlyList<VersionRowTarget>? Rows, string? Error) ParseRowTargets(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (null, "rows must be a JSON array.");
            }

            var targets = new List<VersionRowTarget>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (ReadRowTarget(element) is not { } target)
                {
                    return (null, "Each row target requires numeric layerId and objectId.");
                }

                targets.Add(target);
                if (targets.Count > MaxRestoreRowsPerRequest)
                {
                    return (null, $"At most {MaxRestoreRowsPerRequest} rows can be restored per request.");
                }
            }

            return targets.Count == 0
                ? (null, "rows must contain at least one target.")
                : (targets, null);
        }
        catch (JsonException)
        {
            return (null, "rows is not valid JSON.");
        }
    }

    private static VersionRowTarget? ReadRowTarget(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("layerId", out var layerProp)
            || !element.TryGetProperty("objectId", out var objectProp)
            || layerProp.ValueKind != JsonValueKind.Number
            || objectProp.ValueKind != JsonValueKind.Number
            || !layerProp.TryGetInt32(out var layerId)
            || !objectProp.TryGetInt64(out var objectId))
        {
            return null;
        }

        return new VersionRowTarget(layerId, objectId);
    }

    private static (long? Value, string? Error) ParseOptionalNonNegativeLong(
        IReadOnlyDictionary<string, StringValues> values,
        string name)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(values, name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        return long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? (parsed, null)
            : (null, $"{name} must be a non-negative integer.");
    }

    private static (int Value, string? Error) ParseOptionalBoundedInt(
        IReadOnlyDictionary<string, StringValues> values,
        string name,
        IntBounds bounds)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(values, name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (bounds.Default, null);
        }

        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= bounds.Min && parsed <= bounds.Max
            ? (parsed, null)
            : (bounds.Default, $"{name} must be an integer between {bounds.Min} and {bounds.Max}.");
    }

    private static (IReadOnlyList<int>? Value, string? Error) ParseOptionalLayerIds(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(values, "layers")?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        if (raw.StartsWith('['))
        {
            return ParseLayerIdJsonArray(raw);
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ids = new List<int>(parts.Length);
        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                return (null, "layers must contain integer layer IDs.");
            }

            ids.Add(id);
        }

        return (ids, null);
    }

    private static (IReadOnlyList<int>? Value, string? Error) ParseLayerIdJsonArray(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (null, "layers must be a JSON array or comma-separated list of integers.");
            }

            var ids = new List<int>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var id))
                {
                    return (null, "layers must contain integer layer IDs.");
                }

                ids.Add(id);
            }

            return (ids, null);
        }
        catch (JsonException)
        {
            return (null, "layers is not valid JSON.");
        }
    }

    private static (VersionDifferenceTypes Value, string? Error) ParseDifferenceTypes(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(values, "differenceType")
            ?? GeoServicesRequestValueHelpers.GetValueString(values, "returnDifferenceType");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (VersionDifferenceTypes.All, null);
        }

        var result = VersionDifferenceTypes.None;
        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (token.ToLowerInvariant())
            {
                case "insert":
                case "inserts":
                    result |= VersionDifferenceTypes.Inserts;
                    break;
                case "update":
                case "updates":
                    result |= VersionDifferenceTypes.Updates;
                    break;
                case "delete":
                case "deletes":
                    result |= VersionDifferenceTypes.Deletes;
                    break;
                case "all":
                    result |= VersionDifferenceTypes.All;
                    break;
                default:
                    return (VersionDifferenceTypes.None, "Unsupported differenceType value. Supported: inserts, updates, deletes, all.");
            }
        }

        return (result, null);
    }

    private readonly record struct RouteVersionCall(string ServiceId, string VersionGuid, HttpContext Context);

    private readonly record struct ContextToken(HttpContext Context, CancellationToken CancellationToken);

    private readonly record struct SessionCall
    {
        public required HttpContext Context { get; init; }
        public required IVersionManager VersionManager { get; init; }
        public IReadOnlyDictionary<string, StringValues>? Values { get; init; }
        public required CancellationToken CancellationToken { get; init; }
    }

    private readonly record struct ReadSessionCall
    {
        public required string ServiceId { get; init; }
        public required string VersionGuid { get; init; }
        public required HttpContext Context { get; init; }
        public required IResourceValidator ResourceValidator { get; init; }
        public required IVersionManager VersionManager { get; init; }
        public required VersionSessionAction Action { get; init; }
        public required CancellationToken CancellationToken { get; init; }
    }

    private readonly record struct VersionOwnerCheck
    {
        public required HttpContext Context { get; init; }
        public required IVersionManager VersionManager { get; init; }
        public required Guid VersionId { get; init; }
        public required string VersionGuidString { get; init; }
        public string? ServiceId { get; init; }
    }

    private readonly record struct VersionLookupScope(HttpContext Context, string? ServiceId);

    private readonly record struct DifferencesExecution(HttpContext Context, IVersionManager VersionManager, CancellationToken CancellationToken);

    private readonly record struct RestoreParseInput(Guid VersionId, string Owner, IReadOnlyDictionary<string, StringValues> Values);

    private readonly record struct IntBounds(int Default, int Min, int Max);

    private readonly record struct DifferencesGateResult
    {
        public MetadataV2Service? Service { get; init; }
        public Guid VersionId { get; init; }
        public IReadOnlyDictionary<string, StringValues>? Values { get; init; }
        public IResult? Error { get; init; }
    }

    private readonly record struct PurgeLockAuditRecord
    {
        public required string ServiceId { get; init; }
        public required string VersionGuid { get; init; }
        public required string Actor { get; init; }
        public string? LockOwnerFilter { get; init; }
        public required int PurgedCount { get; init; }
    }
}
