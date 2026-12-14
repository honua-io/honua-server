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

// The services and operations a role grant can name. A grant outside them is stored but matches
// nothing, so a typo in a role would grant nothing and nothing would say why.
internal static class RoleGrantVocabulary
{
    private static readonly FrozenSet<string> KnownOperations = Enum.GetValues<AuthorizationOperation>()
        .Select(static operation => operation.ToWireName())
        .Concat(Enum.GetNames<OperatorOperation>())
        .Concat(ConsoleActionEvaluator.GrantOperations)
        .Append(ConsoleAccessEndpoints.EnvironmentMembershipOperation)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ReservedServices = Enum.GetNames<OperatorResourceType>()
        .Append(AuthorizationOperationExtensions.Wildcard)
        .Append(ConsoleAccessEndpoints.ConsoleAccessService)
        .Append(OperationApprovalAuthorization.ApprovalScope)
        .Append(OperatorAuthorizationEvaluator.OperatorWildcardService)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string ValidOperations = string.Join(", ", KnownOperations.Order(StringComparer.Ordinal));

    public static string? Refusal(IReadOnlyList<PermissionGrantRequest> grants, MetadataV2GraphSnapshot snapshot)
    {
        foreach (var grant in grants)
        {
            var operation = grant?.Operation?.Trim() ?? string.Empty;
            if (!KnownOperations.Contains(operation))
            {
                return $"Validation failed: operation '{operation}' is not known. Valid operations: {ValidOperations}";
            }

            var service = grant!.Service?.Trim() ?? string.Empty;
            if (!ReservedServices.Contains(service) && snapshot.FindService(service) is null)
            {
                return $"Validation failed: service '{service}' does not exist (name the service by its name, or use '*')";
            }
        }

        return null;
    }
}
