// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Helpers;
using Microsoft.AspNetCore.Http;

namespace Honua.Migration;

internal sealed record OgcCoverageImportValidationInput(
    string? ServiceUrl,
    bool HasInventory,
    int? TimeoutSeconds,
    bool? DryRun,
    bool? ApplyMode,
    string ApplyModeErrorMessage);

internal static class OgcCoverageImportRequestValidation
{
    public static async Task<(string ServiceUrl, bool DryRun, bool ApplyMode)?> ValidateAndResolveModeAsync(
        HttpContext context,
        OgcCoverageImportValidationInput input)
    {
        if (string.IsNullOrWhiteSpace(input.ServiceUrl))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "ServiceUrl is required.", StatusCodes.Status400BadRequest);
            return null;
        }

        if (!input.HasInventory)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Inventory is required.", StatusCodes.Status400BadRequest);
            return null;
        }

        if (MigrationTimeoutValidation.Validate(input.TimeoutSeconds, "TimeoutSeconds") is { } timeoutError)
        {
            await AdminResponseWriter.WriteErrorAsync(context, timeoutError, StatusCodes.Status400BadRequest);
            return null;
        }

        // Require explicit applyMode=true when dryRun=false so operators acknowledge state mutation.
        var dryRun = input.DryRun ?? true;
        var applyMode = input.ApplyMode ?? false;
        if (!dryRun && !applyMode)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context,
                input.ApplyModeErrorMessage,
                StatusCodes.Status400BadRequest);
            return null;
        }

        return (input.ServiceUrl, dryRun, applyMode);
    }
}
