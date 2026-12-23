// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal interface IMcpOperatorReadService
{
    Task<JsonElement> ListImportsAsync(
        ClaimsPrincipal principal,
        McpListImportsArgument argument,
        CancellationToken cancellationToken);

    Task<JsonElement> GetImportReportAsync(
        ClaimsPrincipal principal,
        McpGetImportReportArgument argument,
        CancellationToken cancellationToken);

    Task<JsonElement> ListProposalsAsync(
        ClaimsPrincipal principal,
        McpListProposalsArgument argument,
        CancellationToken cancellationToken);
}
