// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Text;
using Honua.Core.Features.Configuration;
using Honua.Core.Features.Security.Abstractions;

namespace Honua.Db.Postgres.Features.Security.ConnectionSecretResolvers;

internal sealed class EnvironmentSecretResolver : IConnectionSecretResolver
{
    internal const string ProviderType = "env";
    private const string ShortPrefix = ProviderType + ":";
    private const string UriPrefix = ProviderType + "://";

    public string ProviderName => ProviderType;

    public Task<string?> ResolveSecretAsync(string secretKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            throw new ArgumentException("Secret key cannot be null or empty", nameof(secretKey));
        }

        if (!TryGetVariableName(secretKey, out var variableName))
        {
            throw new ArgumentException(
                "Invalid secret key format. Expected 'env:VARIABLE_NAME' or 'env://VARIABLE_NAME'.",
                nameof(secretKey));
        }

        var value = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new SecretNotFoundException(
                secretKey,
                $"Environment variable '{variableName}' is not set or is empty.");
        }

        return Task.FromResult<string?>(value);
    }

    public Task<string?> ResolveSecretFreshAsync(string secretKey, CancellationToken cancellationToken = default)
        => ResolveSecretAsync(secretKey, cancellationToken);

    public bool CanResolve(string secretKey)
    {
        try
        {
            return TryGetVariableName(secretKey, out var variableName)
                && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variableName));
        }
        // Intentionally generic: CanResolve is a best-effort capability probe
        // (Environment.GetEnvironmentVariable can only realistically throw under a locked-down
        // security policy); treat any failure as "cannot resolve" rather than adding a logger
        // dependency to this lightweight resolver.
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            return false;
        }
    }

    public async Task<string> ResolveConnectionStringAsync(string connectionStringTemplate, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionStringTemplate))
        {
            return connectionStringTemplate;
        }

        // Single-pass scan into a StringBuilder so substituted values are never re-parsed.
        var builder = new StringBuilder(connectionStringTemplate.Length);
        var cursor = 0;

        while (cursor < connectionStringTemplate.Length)
        {
            var envIndex = connectionStringTemplate.IndexOf(ShortPrefix, cursor, StringComparison.OrdinalIgnoreCase);
            if (envIndex == -1)
            {
                builder.Append(connectionStringTemplate, cursor, connectionStringTemplate.Length - cursor);
                break;
            }

            if (!HasTokenBoundary(connectionStringTemplate, envIndex))
            {
                var literalEnd = envIndex + ShortPrefix.Length;
                builder.Append(connectionStringTemplate, cursor, literalEnd - cursor);
                cursor = literalEnd;
                continue;
            }

            var nextCursor = await AppendExpandedReferenceAsync(builder, new ReferenceScan(connectionStringTemplate, cursor, envIndex), cancellationToken).ConfigureAwait(false);
            if (nextCursor < 0)
            {
                break;
            }

            cursor = nextCursor;
        }

        return builder.ToString();
    }

    private readonly record struct ReferenceScan(string Template, int Cursor, int EnvIndex);

    private async Task<int> AppendExpandedReferenceAsync(
        StringBuilder builder,
        ReferenceScan scan,
        CancellationToken cancellationToken)
    {
        var (template, cursor, envIndex) = scan;
        var isDollarBraced = envIndex >= cursor + 2 && template[envIndex - 2] == '$' && template[envIndex - 1] == '{';
        var isBraced = !isDollarBraced && envIndex >= cursor + 1 && template[envIndex - 1] == '{';
        var spanStart = isDollarBraced ? envIndex - 2 : isBraced ? envIndex - 1 : envIndex;
        var valueStart = envIndex + ShortPrefix.Length;
        var endIndex = isBraced || isDollarBraced
            ? template.IndexOf('}', valueStart)
            : FindBareReferenceEnd(template, valueStart);
        if (endIndex < 0)
        {
            builder.Append(template, cursor, template.Length - cursor);
            return -1;
        }

        builder.Append(template, cursor, spanStart - cursor);
        var resolvedValue = await ResolveSecretAsync(template[envIndex..endIndex], cancellationToken).ConfigureAwait(false);
        var spanEnd = isBraced || isDollarBraced ? endIndex + 1 : endIndex;
        builder.Append(string.IsNullOrEmpty(resolvedValue)
            ? template[spanStart..spanEnd]
            : ConnectionStringSecretTemplateExpander.QuoteConnectionStringValue(resolvedValue));
        return spanEnd;
    }

    private static bool HasTokenBoundary(string value, int envIndex)
    {
        if (envIndex == 0)
        {
            return true;
        }

        var prev = value[envIndex - 1];
        return prev is ';' or '=' or ' ' or '\t' or '{';
    }

    private static int FindBareReferenceEnd(string value, int start)
    {
        var end = start;
        while (end < value.Length && value[end] is not (';' or ' ' or '\t'))
        {
            end++;
        }

        return end;
    }

    internal static bool TryGetVariableName(
        [NotNullWhen(true)] string? secretKey,
        [NotNullWhen(true)] out string? variableName)
    {
        variableName = null;
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            return false;
        }

        string candidate;
        if (secretKey.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            candidate = secretKey[UriPrefix.Length..];
        }
        else if (secretKey.StartsWith(ShortPrefix, StringComparison.OrdinalIgnoreCase))
        {
            candidate = secretKey[ShortPrefix.Length..];
        }
        else
        {
            return false;
        }

        if (candidate.Length == 0
            || candidate.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '=' or '/'))
        {
            return false;
        }

        variableName = candidate;
        return true;
    }
}
