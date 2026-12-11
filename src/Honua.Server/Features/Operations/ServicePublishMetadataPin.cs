// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Operations.Domain;

namespace Honua.Server.Features.Operations;

// Server-set publication pin sealed into the approval payload with the other parameters: the
// fingerprint of the service and folder the proposal publishes into, so unrelated catalog changes
// leave the proposal approvable.
internal static class ServicePublishMetadataPin
{
    public const string ScopeKey = "pinnedPublicationScope";

    public static bool HasAny(OperationRequest request) => request.Parameters.ContainsKey(ScopeKey);

    public static LayerPublicationTarget TargetOf(OperationRequest request)
        => new(request.ServiceName, request.Parameters.GetValueOrDefault("folderId"));

    public static IReadOnlyDictionary<string, string?> With(IReadOnlyDictionary<string, string?> parameters, string scope)
        => new Dictionary<string, string?>(parameters, StringComparer.Ordinal) { [ScopeKey] = scope };

    public static string? TryRead(OperationRequest request)
        => request.Parameters.TryGetValue(ScopeKey, out var scope) && !string.IsNullOrEmpty(scope) ? scope : null;

    public static string Require(OperationRequest request)
        => TryRead(request)
            ?? throw new InvalidOperationException("The approved publication is missing its approved publication scope.");
}
