// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private readonly record struct RowsParseInput(Guid VersionId, IReadOnlyDictionary<string, StringValues> Values);

    private readonly record struct PostTarget(string ServiceId, Guid VersionId, VersionPostRowsRequest? Rows);

    private static Task<VersionJob> StartPostJobAsync(
        IVersionJobRunner jobRunner,
        PostTarget target,
        CancellationToken cancellationToken)
        => target.Rows is { } rows
            ? jobRunner.StartPostRowsAsync(target.ServiceId, rows, cancellationToken)
            : jobRunner.StartPostAsync(target.ServiceId, target.VersionId, cancellationToken);

    private static Task<VersionPostResult> PostVersionAsync(
        IVersionManager versionManager,
        PostTarget target,
        CancellationToken cancellationToken)
        => target.Rows is { } rows
            ? versionManager.PostRowsAsync(rows, cancellationToken)
            : versionManager.PostAsync(target.VersionId, cancellationToken);

    // A null request with no error means that the caller did not name rows, so the whole version is posted.
    private static async Task<(VersionPostRowsRequest? Request, IResult? Error)> ParsePostRowsAsync(
        MetadataV2Service service,
        RowsParseInput input,
        ContextToken call)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(input.Values, "rows");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        var (rows, parseError) = ParseRowTargets(raw);
        if (parseError is not null)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(call.Context, parseError));
        }

        var layerMap = await ResolveAuthorizedLayerMapAsync(service, AuthorizationOperation.Update, call).ConfigureAwait(false);
        if (rows!.Any(row => !layerMap.ByPublicId.ContainsKey(row.LayerId)))
        {
            return (null, StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage));
        }

        var request = new VersionPostRowsRequest
        {
            VersionId = input.VersionId,
            Rows = [.. rows!.Select(row => row with { LayerId = layerMap.ByPublicId[row.LayerId].StorageLayerId })],
            PublicObjectIdFieldsByLayer = ReadPublicObjectIdFields(rows!.Select(row => layerMap.ByPublicId[row.LayerId])),
        };
        return (request, null);
    }

    private static Dictionary<int, string> ReadPublicObjectIdFields(IEnumerable<VmsLayerEntry> layers)
    {
        var fields = new Dictionary<int, string>();
        foreach (var layer in layers.DistinctBy(static layer => layer.StorageLayerId))
        {
            if (GeoServicesObjectIdFieldResolver.ResolveObjectIdField(layer.Resource) is { } objectIdField)
            {
                fields[layer.StorageLayerId] = objectIdField.Name;
            }
        }

        return fields;
    }
}
