// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Security;

public sealed partial class RequestSecretReferenceResolver : IRequestSecretReferenceResolver
{
    private const string MalformedReason =
        "Secret references must be a single 'provider:identifier' value.";

    private readonly IConnectionSecretResolver _inner;
    private readonly RequestSecretReferenceOptions _options;
    private readonly ILogger<RequestSecretReferenceResolver> _logger;

    // Invalid policy entries are reported and never match.
    public RequestSecretReferenceResolver(
        IConnectionSecretResolver inner,
        RequestSecretReferenceOptions options,
        ILogger<RequestSecretReferenceResolver> logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // An invalid entry can never match a grammar-valid reference, so it is inert; report it
        // so the operator can correct the setting instead of failing every request.
        foreach (var error in options.Validate())
        {
            LogInvalidPolicyEntry(_logger, error);
        }
    }

    public RequestSecretReferenceDecision Evaluate(string? reference)
    {
        if (!RequestSecretReference.TryParse(reference, out var parsed))
        {
            return RequestSecretReferenceDecision.Refused(MalformedReason);
        }

        return IsPermitted(parsed)
            ? RequestSecretReferenceDecision.Permitted()
            : RequestSecretReferenceDecision.Refused(RequestSecretReferenceException.ClientSafeMessage);
    }

    public async Task<DestinationBoundSecret> ResolveForDestinationsAsync(
        string reference,
        IReadOnlyList<Uri> destinations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        var parsed = ParsePermitted(reference);
        if (destinations.Count == 0 || !destinations.All(destination => IsBoundTo(parsed, destination)))
        {
            LogUnboundDestination(_logger, parsed.Provider);
            throw new RequestSecretReferenceException();
        }

        return new DestinationBoundSecret(await ResolveValueAsync(parsed, cancellationToken).ConfigureAwait(false), destinations);
    }

    public Task<string> ResolveDataConnectionSecretAsync(string reference, CancellationToken cancellationToken = default)
        => ResolveValueAsync(ParsePermitted(reference), cancellationToken);

    private bool IsBoundTo(RequestSecretReference reference, Uri destination)
        => _options.DestinationBindings.Any(binding => binding.Covers(reference) && binding.Permits(destination));

    private RequestSecretReference ParsePermitted(string reference)
    {
        if (!RequestSecretReference.TryParse(reference, out var parsed))
        {
            LogRefused(_logger, "malformed");
            throw new RequestSecretReferenceException();
        }

        if (!IsPermitted(parsed))
        {
            LogRefused(_logger, parsed.Provider);
            throw new RequestSecretReferenceException();
        }

        return parsed;
    }

    private async Task<string> ResolveValueAsync(RequestSecretReference parsed, CancellationToken cancellationToken)
    {
        string? value;
        try
        {
            value = await _inner.ResolveSecretAsync(parsed.Canonical, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Secret providers can use cancellation to report their own timeout even when the
            // caller's request is still active. Preserve the client-safe resolution contract for
            // those failures, while the filter below lets caller cancellation propagate.
            LogResolutionFailed(_logger, parsed.Provider);
            throw new RequestSecretReferenceException();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogResolutionFailed(_logger, parsed.Provider);
            throw new RequestSecretReferenceException();
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            LogResolutionFailed(_logger, parsed.Provider);
            throw new RequestSecretReferenceException();
        }

        return value;
    }

    private bool IsPermitted(RequestSecretReference reference)
    {
        if (!_options.HasEntries)
        {
            return false;
        }

        if (reference.IsEnvironment)
        {
            var name = reference.Identifier;
            if (_options.AllowedEnvironmentVariables.Contains(name, StringComparer.Ordinal))
            {
                return true;
            }

            // Prefixes never reach configuration-binding variables (Section__Key), and invalid entries are inert.
            return !name.Contains("__", StringComparison.Ordinal) &&
                   _options.AllowedEnvironmentVariablePrefixes.Any(prefix =>
                       !string.IsNullOrEmpty(prefix) &&
                       RequestSecretReferenceOptions.EnvironmentVariableNamePattern().IsMatch(prefix) &&
                       name.StartsWith(prefix, StringComparison.Ordinal));
        }

        if (!_inner.GetSupportedProviders().Contains(reference.Provider, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        return _options.AllowedSecretReferencePrefixes.Any(prefix =>
            RequestSecretReference.TryParse(prefix, out var allowed) &&
            string.Equals(allowed.Provider, reference.Provider, StringComparison.Ordinal) &&
            RequestSecretReference.MatchesPrefix(reference.Identifier, allowed.Identifier));
    }

    [LoggerMessage(EventId = 4449, Level = LogLevel.Error,
        Message = "Ignoring an invalid request secret reference policy entry: {Error}")]
    private static partial void LogInvalidPolicyEntry(ILogger logger, string error);

    [LoggerMessage(EventId = 4450, Level = LogLevel.Warning,
        Message = "Refused a request-supplied secret reference (provider: {Provider}). Permit it under Security:RequestSecretReferences if it is intended.")]
    private static partial void LogRefused(ILogger logger, string provider);

    [LoggerMessage(EventId = 4452, Level = LogLevel.Warning,
        Message = "Refused a request-supplied secret reference (provider: {Provider}): no Security:RequestSecretReferences:DestinationBindings entry permits its destination.")]
    private static partial void LogUnboundDestination(ILogger logger, string provider);

    [LoggerMessage(EventId = 4451, Level = LogLevel.Warning,
        Message = "A permitted request-supplied secret reference could not be resolved (provider: {Provider}).")]
    private static partial void LogResolutionFailed(ILogger logger, string provider);
}

public static class RequestSecretReferenceServiceCollectionExtensions
{
    public static IServiceCollection AddRequestSecretReferenceResolution(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton<IRequestSecretReferenceResolver>(serviceProvider =>
            new RequestSecretReferenceResolver(
                serviceProvider.GetRequiredService<IConnectionSecretResolver>(),
                BindOptions(configuration),
                serviceProvider.GetRequiredService<ILogger<RequestSecretReferenceResolver>>()));

        return services;
    }

    public static RequestSecretReferenceOptions BindOptions(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(RequestSecretReferenceOptions.SectionName);
        return new RequestSecretReferenceOptions
        {
            AllowedEnvironmentVariables = ReadList(section, nameof(RequestSecretReferenceOptions.AllowedEnvironmentVariables)),
            AllowedEnvironmentVariablePrefixes = ReadList(section, nameof(RequestSecretReferenceOptions.AllowedEnvironmentVariablePrefixes)),
            AllowedSecretReferencePrefixes = ReadList(section, nameof(RequestSecretReferenceOptions.AllowedSecretReferencePrefixes)),
            DestinationBindings = section.GetSection(nameof(RequestSecretReferenceOptions.DestinationBindings)).GetChildren()
                .Select(ReadBinding)
                .ToArray()
        };
    }

    private static RequestSecretDestinationBinding ReadBinding(IConfigurationSection section)
        => new()
        {
            ReferencePrefix = section[nameof(RequestSecretDestinationBinding.ReferencePrefix)]?.Trim() ?? string.Empty,
            Destinations = ReadList(section, nameof(RequestSecretDestinationBinding.Destinations))
        };

    private static string[] ReadList(IConfigurationSection section, string key)
        => section.GetSection(key).GetChildren()
            .Select(child => child.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .ToArray();
}
