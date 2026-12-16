// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using Honua.Core.Features.RateLimiting.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Infrastructure.Validation;

namespace Honua.Server.Features.Admin;

internal static class RateLimitPolicyValidation
{
    internal static RateLimitPolicy ApplyPolicyUpdate(RateLimitPolicy existing, UpdateRateLimitPolicyRequest request) => new()
    {
        PolicyId = existing.PolicyId,
        Name = request.Name ?? existing.Name,
        Scope = existing.Scope,
        Key = existing.Key,
        RequestsPerWindow = request.RequestsPerWindow ?? existing.RequestsPerWindow,
        WindowDuration = request.WindowDurationSeconds.HasValue
            ? TimeSpan.FromSeconds(request.WindowDurationSeconds.Value)
            : existing.WindowDuration,
        Enabled = request.Enabled ?? existing.Enabled,
        CreatedAt = existing.CreatedAt,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    internal static string? ValidateCreatePolicyRequest(CreateRateLimitPolicyRequest request)
    {
        var validationResults = new List<ValidationResult>();
        if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
        {
            var errors = string.Join(", ", validationResults.Select(r => r.ErrorMessage));
            return $"Validation failed: {errors}";
        }

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Any(char.IsControl))
        {
            return "Validation failed: name must not be empty or contain control characters.";
        }

        if (!RateLimitScopes.IsKnown(request.Scope))
        {
            return $"Unknown scope '{request.Scope}'. Valid tiers: '{RateLimitScopes.Plan}', '{RateLimitScopes.Tenant}', '{RateLimitScopes.ApiKey}', '{RateLimitScopes.Endpoint}'.";
        }

        return null;
    }

    internal static string? ValidateUpdatePolicyRequest(UpdateRateLimitPolicyRequest request)
    {
        var validationResults = new List<ValidationResult>();
        if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
        {
            var errors = string.Join(", ", validationResults.Select(r => r.ErrorMessage));
            return $"Validation failed: {errors}";
        }

        if (request.Name is not null && (string.IsNullOrWhiteSpace(request.Name) || request.Name.Any(char.IsControl)))
        {
            return "Validation failed: name must not be empty or contain control characters.";
        }

        return null;
    }
}
