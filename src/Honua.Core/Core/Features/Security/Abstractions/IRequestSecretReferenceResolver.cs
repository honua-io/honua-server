// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Security.Abstractions;

public readonly record struct RequestSecretReferenceDecision(bool IsPermitted, string? Reason)
{
    public static RequestSecretReferenceDecision Permitted() => new(true, null);

    public static RequestSecretReferenceDecision Refused(string reason) => new(false, reason);
}

// A request-supplied reference must be a whole-string provider:identifier and must be allowed by policy; an empty policy permits nothing. Request paths must use this resolver, because a configuration secret resolver accepts a reference with no request policy.
public interface IRequestSecretReferenceResolver
{
    // The decision does not depend on whether the named secret exists.
    RequestSecretReferenceDecision Evaluate(string? reference);

    // For a secret sent to a remote service: a destination binding must name the origin of every destination.
    Task<DestinationBoundSecret> ResolveForDestinationsAsync(
        string reference,
        IReadOnlyList<Uri> destinations,
        CancellationToken cancellationToken = default);

    // For a data-connection secret, whose value is a connection string that names its own host.
    Task<string> ResolveDataConnectionSecretAsync(string reference, CancellationToken cancellationToken = default);
}

public static class RequestSecretReferenceResolverExtensions
{
    // Checked before a change is filed for approval, so a person never approves a connection
    // the server would refuse when it runs.
    public static string? RefusalFor(this IRequestSecretReferenceResolver resolver, string? reference)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var decision = resolver.Evaluate(reference);
        return decision.IsPermitted
            ? null
            : $"secretReference: {decision.Reason} Use a secret under the install's connection prefix, or ask a person to register the connection in the Console.";
    }
}

// The refusal message never contains the reference identifier or any resolved value.
public sealed class RequestSecretReferenceException : Exception
{
    public const string ClientSafeMessage = "The secret reference is not permitted or could not be resolved.";

    public const string UnboundDestinationMessage = "The secret is not permitted for this destination.";

    public RequestSecretReferenceException()
        : base(ClientSafeMessage)
    {
    }

    public RequestSecretReferenceException(string message)
        : base(message)
    {
    }

    public RequestSecretReferenceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
