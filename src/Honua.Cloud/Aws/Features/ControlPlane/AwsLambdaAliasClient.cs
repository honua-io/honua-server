// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Honua.Cloud.Aws.Features;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.ControlPlane;

internal sealed record AwsLambdaAliasState
{
    public required string AliasName { get; init; }

    public string? AliasArn { get; init; }

    public string? AliasInvokeArn { get; init; }

    public string? FunctionVersion { get; init; }

    public IReadOnlyDictionary<string, double> AdditionalVersionWeights { get; init; } = new Dictionary<string, double>(StringComparer.Ordinal);
}

internal interface IAwsLambdaAliasClient
{
    Task<AwsLambdaAliasState> GetAliasAsync(
        string functionName,
        string aliasName,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default);

    Task<AwsLambdaAliasState> UpdateAliasAsync(
        string functionName,
        string aliasName,
        string functionVersion,
        IReadOnlyDictionary<string, double>? additionalVersionWeights,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default);
}

internal sealed partial class AwsSdkLambdaAliasClient : IAwsLambdaAliasClient
{
    private static readonly string[] ServiceHostSuffixes = [".amazonaws.com", ".amazonaws.com.cn"];
    public async Task<AwsLambdaAliasState> GetAliasAsync(
        string functionName,
        string aliasName,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        using var client = CreateClient(region, serviceUrl);
        var response = await client.GetAliasAsync(
            new GetAliasRequest
            {
                FunctionName = functionName,
                Name = aliasName
            },
            cancellationToken).ConfigureAwait(false);

        return ToState(
            response.Name,
            response.AliasArn,
            response.FunctionVersion,
            response.RoutingConfig?.AdditionalVersionWeights);
    }

    public async Task<AwsLambdaAliasState> UpdateAliasAsync(
        string functionName,
        string aliasName,
        string functionVersion,
        IReadOnlyDictionary<string, double>? additionalVersionWeights,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        using var client = CreateClient(region, serviceUrl);
        var response = await client.UpdateAliasAsync(
            new UpdateAliasRequest
            {
                FunctionName = functionName,
                Name = aliasName,
                FunctionVersion = functionVersion,
                RoutingConfig = new AliasRoutingConfiguration
                {
                    AdditionalVersionWeights = additionalVersionWeights is { Count: > 0 }
                        ? new Dictionary<string, double>(additionalVersionWeights, StringComparer.Ordinal)
                        : new Dictionary<string, double>(StringComparer.Ordinal)
                }
            },
            cancellationToken).ConfigureAwait(false);

        return ToState(
            response.Name,
            response.AliasArn,
            response.FunctionVersion,
            response.RoutingConfig?.AdditionalVersionWeights);
    }

    // Visible for testing. Applies an opt-in, config-driven ServiceURL override (for example a
    // LocalStack Community Lambda endpoint) when supplied; when unset the client uses the default
    // regional endpoint, keeping production behaviour unchanged.
    internal static AmazonLambdaClient CreateClient(string? region, string? serviceUrl)
    {
        if (!string.IsNullOrWhiteSpace(serviceUrl) && ValidateServiceUrl(serviceUrl) is { } serviceUrlError)
        {
            throw new ArgumentException($"AWS Lambda service URL {serviceUrlError}", nameof(serviceUrl));
        }

        var config = new AmazonLambdaConfig();

        // An explicit endpoint takes precedence for the request URL while the region (when set)
        // stays the SigV4 signing region. Unset = default regional endpoint.
        AwsClientEndpoint.Apply(config, region, serviceUrl);

        return new AmazonLambdaClient(config);
    }

    internal static string? ValidateServiceUrl(string serviceUrl)
        => ProviderEndpointPolicy.Validate(serviceUrl, ServiceHostSuffixes)
            ?? (IsLoopbackOrLambdaHost(serviceUrl) ? null : "host must be an AWS Lambda service endpoint.");

    private static bool IsLoopbackOrLambdaHost(string serviceUrl)
        => Uri.TryCreate(serviceUrl.Trim(), UriKind.Absolute, out var uri)
            && (uri.IsLoopback || LambdaServiceHost().IsMatch(uri.IdnHost.TrimEnd('.')));

    [GeneratedRegex(
        @"^(?:fips\.)?lambda(?:-fips)?\.[a-z0-9-]+\.amazonaws\.com(?:\.cn)?$|^[a-z0-9-]+\.lambda\.[a-z0-9-]+\.vpce\.amazonaws\.com(?:\.cn)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LambdaServiceHost();

    private static AwsLambdaAliasState ToState(
        string aliasName,
        string? aliasArn,
        string? functionVersion,
        IDictionary<string, double>? additionalVersionWeights)
        => new()
        {
            AliasName = aliasName,
            AliasArn = aliasArn,
            AliasInvokeArn = aliasArn,
            FunctionVersion = functionVersion,
            AdditionalVersionWeights = additionalVersionWeights is { Count: > 0 } weights
                ? new Dictionary<string, double>(weights, StringComparer.Ordinal)
                : new Dictionary<string, double>(StringComparer.Ordinal)
        };
}
