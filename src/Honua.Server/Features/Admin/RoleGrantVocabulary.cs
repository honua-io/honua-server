// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Console;
using Honua.Server.Features.Console.Services;

namespace Honua.Server.Features.Admin;

internal readonly record struct RoleGrantCheck(IReadOnlyList<PermissionGrant> Grants, string? Refusal);

// The services and operations a role grant can name, so a grant that would match nothing is refused.
internal static class RoleGrantVocabulary
{
    private const string LegacyWorkspaceMembershipOperation = "workspace-membership";

    // Each operation in any letter case, mapped to the spelling every evaluator matches: the Console
    // evaluator compares exactly, while data-plane and operator evaluators ignore case.
    private static readonly FrozenDictionary<string, string> CanonicalOperations = Enum.GetValues<AuthorizationOperation>()
        .Select(static operation => operation.ToWireName())
        .Concat(ConsoleActionEvaluator.GrantOperations)
        .Append(ConsoleAccessEndpoints.EnvironmentMembershipOperation)
        .Append(LegacyWorkspaceMembershipOperation)
        .Concat(Enum.GetNames<OperatorOperation>())
        .DistinctBy(static operation => operation, StringComparer.OrdinalIgnoreCase)
        .ToFrozenDictionary(static operation => operation, static operation => operation, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ReservedServices = Enum.GetNames<OperatorResourceType>()
        .Append(AuthorizationOperationExtensions.Wildcard)
        .Append(ConsoleAccessEndpoints.ConsoleAccessService)
        .Append(OperationApprovalAuthorization.ApprovalScope)
        .Append(OperatorAuthorizationEvaluator.OperatorWildcardService)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string ValidOperations = string.Join(", ", CanonicalOperations.Values.Order(StringComparer.Ordinal));

    public static RoleGrantCheck Check(IReadOnlyList<PermissionGrantRequest> requested, MetadataV2GraphSnapshot snapshot)
    {
        var grants = new List<PermissionGrant>(requested.Count);
        foreach (var grant in requested)
        {
            var service = grant?.Service?.Trim() ?? string.Empty;
            var operation = grant?.Operation?.Trim() ?? string.Empty;
            if (!CanonicalOperations.TryGetValue(operation, out var canonicalOperation))
            {
                return new RoleGrantCheck([], $"Validation failed: operation '{operation}' is not known. Valid operations: {ValidOperations}");
            }

            if (!ReservedServices.Contains(service) && snapshot.FindService(service) is null)
            {
                return new RoleGrantCheck([], $"Validation failed: service '{service}' does not exist (name the service by its name, or use '*')");
            }

            grants.Add(new PermissionGrant { Service = service, Layer = grant!.Layer, Operation = canonicalOperation });
        }

        return new RoleGrantCheck(grants, null);
    }
}
