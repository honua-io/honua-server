// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Honua.Core.Features.Capabilities;

public sealed class CapabilitiesOmissionStoreOptions
{
    public const string SectionName = "Capabilities:Omissions";

    public static readonly TimeSpan DefaultEntryTtl = TimeSpan.FromMinutes(15);

    public const int DefaultMaxEntries = 1_000;

    public const int DefaultQueryLimit = 100;

    public const int MaxQueryLimit = 500;

    public TimeSpan EntryTtl { get; set; } = DefaultEntryTtl;

    public int MaxEntries { get; set; } = DefaultMaxEntries;
}

public sealed class CapabilitiesOmissionStoreOptionsValidator : IValidateOptions<CapabilitiesOmissionStoreOptions>
{
    public ValidateOptionsResult Validate(string? name, CapabilitiesOmissionStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.EntryTtl <= TimeSpan.Zero || options.EntryTtl > TimeSpan.FromDays(7))
        {
            return ValidateOptionsResult.Fail(
                $"{CapabilitiesOmissionStoreOptions.SectionName}:EntryTtl must be greater than zero and at most 7 days.");
        }

        if (options.MaxEntries < 1 || options.MaxEntries > 100_000)
        {
            return ValidateOptionsResult.Fail(
                $"{CapabilitiesOmissionStoreOptions.SectionName}:MaxEntries must be between 1 and 100000.");
        }

        return ValidateOptionsResult.Success;
    }
}

public sealed record CapabilitiesOmissionKey(string ResourceId, string Protocol, string Scope);

public sealed record CapabilitiesOmissionRecord
{
    public required string ResourceId { get; init; }
    public required string Protocol { get; init; }
    public required string Scope { get; init; }
    public required string ErrorClass { get; init; }
    public DateTimeOffset ObservedAt { get; init; }
}

public sealed record CapabilitiesOmissionEntry
{
    public required string ResourceId { get; init; }
    public required string Protocol { get; init; }
    public required string Scope { get; init; }
    public required string ErrorClass { get; init; }
    public DateTimeOffset ObservedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
}

public sealed record CapabilitiesOmissionQuery
{
    public string? Protocol { get; init; }
    public string? Scope { get; init; }
    public string? ResourceId { get; init; }
    public int Limit { get; init; } = CapabilitiesOmissionStoreOptions.DefaultQueryLimit;
}

// Ensures omission records keep only bounded identifiers and validated exception type names,
// never exception messages, stack traces, SQL, or paths.
public static partial class CapabilitiesOmissionSanitizer
{
    public const string UnknownErrorClass = "UnknownException";

    public const int MaxIdentifierLength = 256;

    public const int MaxProtocolLength = 32;

    public const int MaxErrorClassLength = 128;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9._+`]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorClassRegex();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProtocolRegex();

    public static string SanitizeErrorClass(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return SanitizeErrorClass(exception.GetType().Name);
    }

    public static string SanitizeErrorClass(string? rawErrorClass)
    {
        if (string.IsNullOrWhiteSpace(rawErrorClass))
        {
            return UnknownErrorClass;
        }

        var trimmed = rawErrorClass.Trim();
        return trimmed.Length <= MaxErrorClassLength && ErrorClassRegex().IsMatch(trimmed)
            ? trimmed
            : UnknownErrorClass;
    }

    public static string NormalizeProtocol(string protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol))
        {
            throw new ArgumentException("Protocol is required.", nameof(protocol));
        }

        var normalized = protocol.Trim().ToLowerInvariant();
        if (normalized.Length > MaxProtocolLength || !ProtocolRegex().IsMatch(normalized))
        {
            throw new ArgumentException("Protocol identifier is invalid.", nameof(protocol));
        }

        return normalized;
    }

    public static string NormalizeIdentifier(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{paramName} is required.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length > MaxIdentifierLength || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException($"{paramName} is invalid.", paramName);
        }

        return trimmed;
    }

    public static string? NormalizeFilter(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static string? NormalizeProtocolFilter(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    public static int ClampLimit(int limit) =>
        Math.Clamp(limit, 1, CapabilitiesOmissionStoreOptions.MaxQueryLimit);

    public static CapabilitiesOmissionEntry ToEntry(
        CapabilitiesOmissionRecord record,
        TimeSpan ttl,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var resourceId = NormalizeIdentifier(record.ResourceId, nameof(record.ResourceId));
        var protocol = NormalizeProtocol(record.Protocol);
        var scope = NormalizeIdentifier(record.Scope, nameof(record.Scope));
        var errorClass = SanitizeErrorClass(record.ErrorClass);
        var observedAt = record.ObservedAt == default
            ? timeProvider.GetUtcNow()
            : record.ObservedAt.ToUniversalTime();
        var expiresAt = observedAt.Add(ttl);

        return new CapabilitiesOmissionEntry
        {
            ResourceId = resourceId,
            Protocol = protocol,
            Scope = scope,
            ErrorClass = errorClass,
            ObservedAt = observedAt,
            ExpiresAt = expiresAt,
        };
    }
}
