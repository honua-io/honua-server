// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Ai.Protocols.Mcp;

internal static class McpResourceUris
{
    public const string Scheme = "honua";

    public const string JobsPrefix = "honua://jobs/";
    public const string JobResultsSuffix = "/results";
    public const string JobReportSuffix = "/report";
    public const string ResultsPrefix = "honua://results/";
    public const string WorkspacesPrefix = "honua://workspaces/";
    public const string ProposalsPrefix = "honua://proposals/";
    public const string CatalogProcesses = "honua://catalog/processes";
    public const string CatalogFeatures = "honua://catalog/features";
    public const string StylesPrefix = "honua://styles/";
    public const string OpsHealth = "honua://ops/health";
    public const string OpsFindings = "honua://ops/findings";

    public const string PublishedServicesRoot = "honua://published-services";
    public const string PublishedServicesPrefix = "honua://published-services/";
    public const string DeploymentsRoot = "honua://deployments";
    public const string DeploymentsPrefix = "honua://deployments/";
    public const string MapsRoot = "honua://maps";
    public const string MapsPrefix = "honua://maps/";
    public const string AppsRoot = "honua://apps";
    public const string AppsPrefix = "honua://apps/";
    public const string ReceiptsPrefix = "honua://receipts/";
    public const string LayersPrefix = "honua://layers/";
    public const string OperationsPrefix = "honua://operations/";
    public const string AgentsSuffix = "/agents";

    public static string JobUri(string jobId) => $"{JobsPrefix}{jobId}";

    public static string JobResultsUri(string jobId) => $"{JobsPrefix}{jobId}{JobResultsSuffix}";

    public static string ResultPackageUri(string resultPackageId) => $"{ResultsPrefix}{resultPackageId}";

    public static string ProposalUri(string proposalId) => $"{ProposalsPrefix}{proposalId}";

    public static string WorkspaceUri(string workspaceId) => $"{WorkspacesPrefix}{workspaceId}";

    public static string PublishedServiceUri(string serviceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(serviceId);
        return PublishedServicesPrefix + Uri.EscapeDataString(serviceId);
    }

    public static bool TryParsePublishedServiceUri(string uri, out string serviceId)
    {
        serviceId = string.Empty;
        if (uri is null || !uri.StartsWith(PublishedServicesPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var encoded = uri[PublishedServicesPrefix.Length..];
        if (encoded.Length == 0 || encoded.Contains('/'))
        {
            return false;
        }

        var decoded = Uri.UnescapeDataString(encoded);
        if (decoded.Length == 0 || !string.Equals(PublishedServiceUri(decoded), uri, StringComparison.Ordinal))
        {
            return false;
        }

        serviceId = decoded;
        return true;
    }

    public static string StyleUri(string styleId) => StylesPrefix + Uri.EscapeDataString(styleId);

    // Null when the address names no style. Accepts characters a client left unescaped, such as a space.
    public static string? StyleIdFrom(string uri)
    {
        var styleId = uri.StartsWith(StylesPrefix, StringComparison.Ordinal) && uri.IndexOfAny(['?', '#']) < 0
            ? Uri.UnescapeDataString(uri[StylesPrefix.Length..])
            : null;
        return string.IsNullOrWhiteSpace(styleId) ? null : styleId;
    }

    public static string DeploymentUri(string deploymentId) => $"{DeploymentsPrefix}{deploymentId}";

    public static string MapUri(string mapId) => $"{MapsPrefix}{mapId}";

    public static string ProvenanceReceiptUri(string receiptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        return ReceiptsPrefix + receiptId.Trim();
    }

    public static string? ParseProvenanceReceiptUri(string uri)
    {
        if (uri is null || !uri.StartsWith(ReceiptsPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var candidate = uri[ReceiptsPrefix.Length..];
        return IsSafeSingleSegment(candidate) && candidate.Length <= 200 ? candidate : null;
    }

    public static string LayerAgentNoteUri(string layerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(layerId);
        var sanitized = Honua.Core.Features.Metadata.AgentNotes.AgentNoteUntrustedTextSanitizer
            .SanitizeUriPathSegment(layerId, 180);
        return $"{LayersPrefix}{sanitized}{AgentsSuffix}";
    }

    public static string? ParseLayerAgentNoteUri(string uri) => ParseSuffixedPathUri(uri, LayersPrefix);

    public static string OperationAgentNoteUri(string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        var sanitized = Honua.Core.Features.Metadata.AgentNotes.AgentNoteUntrustedTextSanitizer
            .SanitizeUriPathSegment(operationId.Replace('.', '/'), 180);
        return $"{OperationsPrefix}{sanitized}{AgentsSuffix}";
    }

    public static string? ParseOperationAgentNoteUri(string uri) => ParseSuffixedPathUri(uri, OperationsPrefix);

    private static string? ParseSuffixedPathUri(string uri, string prefix)
    {
        if (uri is null
            || !uri.StartsWith(prefix, StringComparison.Ordinal)
            || !uri.EndsWith(AgentsSuffix, StringComparison.Ordinal))
        {
            return null;
        }

        var length = uri.Length - prefix.Length - AgentsSuffix.Length;
        if (length <= 0 || length > 200)
        {
            return null;
        }

        var candidate = uri.Substring(prefix.Length, length);
        return IsSafeRelativePath(candidate) ? candidate : null;
    }

    private static bool IsSafeSingleSegment(string value)
    {
        if (value.Length == 0 || value.Contains('/') || value.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-' or ':'))
            {
                return false;
            }
        }

        return char.IsAsciiLetterOrDigit(value[0]);
    }

    private static bool IsSafeRelativePath(string value)
    {
        if (value.Length == 0
            || value.StartsWith('/')
            || value.EndsWith('/')
            || value.Contains("//", StringComparison.Ordinal)
            || value.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-' or '/' or ':'))
            {
                return false;
            }
        }

        return true;
    }
}
