// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Provenance;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Geoprocessing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Resources;

internal sealed class ProvenanceReceiptResource : IMcpResource
{
    public const string Template = McpResourceUris.ReceiptsPrefix + "{receiptId}";

    private readonly IMcpProvenanceReceiptStore? _store;
    private readonly ILogger<ProvenanceReceiptResource> _logger;

    public ProvenanceReceiptResource(
        IMcpProvenanceReceiptStore? store,
        ILogger<ProvenanceReceiptResource> logger)
    {
        _store = store;
        _logger = logger;
    }

    public string Family => McpTelemetry.ResourceFamily.JobResults;

    public IReadOnlyList<McpResourceDescriptor> Describe() => [];

    public IReadOnlyList<McpResourceTemplateDescriptor> DescribeTemplates() =>
    [
        new McpResourceTemplateDescriptor
        {
            UriTemplate = Template,
            Name = "MCP provenance receipt",
            Description = "Caller-authorized provenance receipt (honua.mcp-answer-provenance/v1) for a prior MCP tool answer.",
            MimeType = McpResourceHelpers.JsonMimeType,
        },
    ];

    public bool CanHandle(string uri) => McpResourceUris.ParseProvenanceReceiptUri(uri) is not null;

    public async Task<McpResourcesReadResult> ReadAsync(
        HttpContext httpContext,
        string uri,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GetProvenanceReceipt");
        McpAuthorizationHelper.EnsurePrincipal(httpContext);

        if (McpResourceUris.ParseProvenanceReceiptUri(uri) is not { } receiptId)
        {
            throw new GeoprocessingValidationException("The provenance receipt URI is not canonically encoded.");
        }

        McpLog.ResourceRead(_logger, Family, uri);

        var store = _store ?? httpContext.RequestServices?.GetService<IMcpProvenanceReceiptStore>();
        if (store is null)
        {
            throw new GeoprocessingNotFoundException($"Provenance receipt '{receiptId}' not found.");
        }

        var caller = McpProvenanceCallerContext.TryResolve(httpContext);
        if (caller is null)
        {
            throw new GeoprocessingNotFoundException($"Provenance receipt '{receiptId}' not found.");
        }

        var record = await store
            .TryGetAuthorizedAsync(receiptId, caller, cancellationToken)
            .ConfigureAwait(false);
        if (record is null)
        {
            throw new GeoprocessingNotFoundException($"Provenance receipt '{receiptId}' not found.");
        }

        return McpResourceHelpers.SingleJsonContent(
            uri,
            record.ToView(),
            McpProvenanceJsonContext.Default.McpProvenanceReceiptView);
    }
}
