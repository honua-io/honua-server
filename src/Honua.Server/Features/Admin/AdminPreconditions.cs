// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin;

internal sealed record IdempotencyKeyRead(string? Key, IResult? Error);

internal static class AdminPreconditions
{
    internal const int MaxIdempotencyKeyLength = 512;

    internal static string? ReadIfMatch(HttpContext context)
    {
        var raw = string.Join(',', context.Request.Headers.IfMatch.Where(static v => !string.IsNullOrWhiteSpace(v)));
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    internal static bool ETagMatches(string? expected, string actual)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return true;
        }

        var normalizedActual = UnquoteETag(actual);
        foreach (var candidate in expected.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(candidate, "*", StringComparison.Ordinal)
                || string.Equals(UnquoteETag(candidate), normalizedActual, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static IdempotencyKeyRead ReadIdempotencyKey(HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var values) || values.Count == 0)
        {
            return new(null, null);
        }

        var trimmed = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new(null, ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status400BadRequest, "Idempotency-Key header must not be empty."));
        }

        if (trimmed.Length > MaxIdempotencyKeyLength)
        {
            return new(null, ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                $"Idempotency-Key header must be at most {MaxIdempotencyKeyLength} characters."));
        }

        return new(trimmed, null);
    }

    internal static string HashActor(HttpContext context)
        => HashSha256Hex(ActorResolver.Resolve(context, ActorResolution.SubjectOrName));

    internal static string HashSha256Hex(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string HashSha256Hex(ReadOnlySpan<byte> bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static string ComputeWorkflowPackageETag(WorkflowPackage package)
    {
        var graphHash = WorkflowPackageGraphHasher.Compute(package.Graph);
        var material = string.Join(
            '|',
            package.PackageId,
            package.UpdatedAt.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
            package.LatestVersion?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            package.Name,
            package.Description ?? string.Empty,
            package.Namespace ?? string.Empty,
            graphHash);
        return $"\"{HashSha256Hex(material)[..32]}\"";
    }

    private static string UnquoteETag(string value)
    {
        var span = value.AsSpan().Trim();
        if (span.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..].Trim();
        }

        return span.Length >= 2 && span[0] == '"' && span[^1] == '"'
            ? span[1..^1].ToString()
            : span.ToString();
    }
}
