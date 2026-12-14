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

    // Data-plane and operator grants match their operation ignoring case; Console grants match exactly.
    private static readonly FrozenSet<string> OperationsIgnoringCase = Enum.GetValues<AuthorizationOperation>()
        .Select(static operation => operation.ToWireName())
        .Concat(Enum.GetNames<OperatorOperation>())
        .Append(AuthorizationOperationExtensions.Wildcard)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ConsoleOperations =
        ConsoleActionEvaluator.GrantOperations.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> ConsoleAccessOperations =
        new[] { ConsoleAccessEndpoints.EnvironmentMembershipOperation, LegacyWorkspaceMembershipOperation }
            .ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> ReservedServices = Enum.GetNames<OperatorResourceType>()
        .Append(AuthorizationOperationExtensions.Wildcard)
        .Append(OperationApprovalAuthorization.ApprovalScope)
        .Append(OperatorAuthorizationEvaluator.OperatorWildcardService)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string ValidOperations = string.Join(", ",
        OperationsIgnoringCase.Concat(ConsoleOperations).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    public static RoleGrantCheck Check(IReadOnlyList<PermissionGrantRequest> requested, MetadataV2GraphSnapshot snapshot)
    {
        var grants = new List<PermissionGrant>(requested.Count);
        foreach (var grant in requested)
        {
            var service = grant?.Service?.Trim() ?? string.Empty;
            var operation = grant?.Operation?.Trim() ?? string.Empty;
            if (Refusal(service, operation, snapshot) is { } refusal)
            {
                return new RoleGrantCheck([], refusal);
            }

            grants.Add(new PermissionGrant { Service = service, Layer = grant!.Layer, Operation = operation });
        }

        return new RoleGrantCheck(grants, null);
    }

    private static string? Refusal(string service, string operation, MetadataV2GraphSnapshot snapshot)
    {
        if (string.Equals(service, ConsoleAccessEndpoints.ConsoleAccessService, StringComparison.OrdinalIgnoreCase))
        {
            return ConsoleAccessOperations.Contains(operation)
                ? null
                : $"Validation failed: operation '{operation}' is not a {ConsoleAccessEndpoints.ConsoleAccessService} operation. Valid operations: {string.Join(", ", ConsoleAccessOperations)}";
        }

        if (!OperationsIgnoringCase.Contains(operation) && !ConsoleOperations.Contains(operation))
        {
            return $"Validation failed: operation '{operation}' is not known. Valid operations: {ValidOperations}";
        }

        return ReservedServices.Contains(service) || snapshot.FindService(service) is not null
            ? null
            : $"Validation failed: service '{service}' does not exist (name the service by its name, or use '*')";
    }
}
