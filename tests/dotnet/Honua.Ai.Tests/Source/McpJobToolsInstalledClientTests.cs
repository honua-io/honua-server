// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Extensions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
public sealed class McpJobToolsInstalledClientTests
{
    private static readonly string[] OwnerPermissions = ["admin:*"];
    private static readonly string[] ReaderPermissions = ["admin:read"];

    [ExternalServiceTest("HONUA_MCP_JOB_CLIENT")]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task PublishedSdk_SubmitsPollsAndReadsGeometry_AndDeniesAnotherCaller()
    {
        await using var fixture = new WebAppFixture().WithProductionJobSubstrate().UseKestrel().WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Licensing:DevGrantEdition", "Pro");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ConfigureServices(services => services.AddJobWorker());
        await fixture.InitializeAsync();
        using var admin = fixture.CreateAdminClient();
        var ownerKey = await CreateApiKeyAsync(admin, "job-result-owner", OwnerPermissions);
        var readerKey = await CreateApiKeyAsync(admin, "job-result-reader", ReaderPermissions);

        using var receipt = await RunInstalledClientAsync(admin.BaseAddress!, ownerKey, readerKey);
        var result = receipt.RootElement;
        result.GetProperty("schema").GetString().Should().Be("honua.mcp-job-tools-journey/v1");
        result.GetProperty("sdkVersion").GetString().Should().Be("1.32.1");
        result.GetProperty("agentExecutionPolicy").GetString().Should().Be(ExecutePlanTool.AgentApprovalPolicyRef);
        result.GetProperty("status").GetString().Should().Be("Succeeded");
        result.GetProperty("resultStatus").GetString().Should().Be("Completed");
        result.GetProperty("crossUserRead").GetString().Should().Be("not_found");
        result.GetProperty("crossUserListed").GetBoolean().Should().BeFalse();
        var receipts = RepositoryPaths.Resolve("artifacts", "mcp-job-tools");
        Directory.CreateDirectory(receipts);
        await File.WriteAllTextAsync(Path.Join(receipts, "installed-client.json"), result.GetRawText());
    }

    private static async Task<string> CreateApiKeyAsync(HttpClient admin, string name, string[] permissions)
    {
        using var keyResponse = await admin.PostAsJsonAsync("/api/v1/admin/api-keys", new { name, permissions });
        keyResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        using var keyBody = JsonDocument.Parse(await keyResponse.Content.ReadAsStringAsync());
        return keyBody.RootElement.GetProperty("data").GetProperty("key").GetString()!;
    }

    private static async Task<JsonDocument> RunInstalledClientAsync(Uri baseAddress, string ownerKey, string readerKey)
    {
        var start = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = RepositoryPaths.Resolve()
        };
        start.ArgumentList.Add(RepositoryPaths.Resolve("scripts", "qualification", "mcp", "job-results-journey.mjs"));
        start.ArgumentList.Add(baseAddress.ToString());
        start.Environment["HONUA_MCP_JOB_OWNER_KEY"] = ownerKey;
        start.Environment["HONUA_MCP_JOB_SUBMIT_KEY"] = WebAppFixture.SharedAdminPassword;
        start.Environment["HONUA_MCP_JOB_OTHER_KEY"] = readerKey;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(75));
            process.ExitCode.Should().Be(0, await stderr);
            return JsonDocument.Parse(await stdout);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }
}
