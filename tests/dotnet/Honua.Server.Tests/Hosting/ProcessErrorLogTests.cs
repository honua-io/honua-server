// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Hosting;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Testcontainers.PostgreSql;

namespace Honua.Server.Tests.Hosting;

[Protocol(TestProtocols.Infrastructure)]
public sealed class ProcessErrorLogTests
{
    private const string LoopbackDatabase = "Host=127.0.0.1;Port=5432;Database=honua;Username=honua;Password=unused";

    private static readonly string[] InheritedKeysToRemove =
    [
        "HONUA_SKIP_MIGRATIONS",
        "HONUA_MIGRATE_ONLY",
        "HONUA_REGISTER_TEST_INFRASTRUCTURE",
        "HONUA_TEST_SCHEMA_HEADERS",
        "HONUA_DB_DEGRADED_START",
        "AWS_LAMBDA_FUNCTION_NAME",
        "HONUA_PROTOCOL_PROFILE",
        "HONUA_SETTINGS_DOCUMENT",
    ];

    [UnitTest]
    public void Write_AsJson_KeepsAMessageWithQuotesBracesAndLineBreaksOnOneLine()
    {
        const string message = "'Operations:SecretChannel:KeyRingProvider' must select {AwsKms}\nSecond line.";

        var output = Write(new(message, ProcessErrorLog.RefusalEventKind), ProcessErrorLog.Format.Json);

        var entry = JsonLines(output).Should().ContainSingle().Which;
        entry.GetProperty("@l").GetString().Should().Be("Fatal");
        entry.GetProperty("@mt").GetString().Should().Be(message);
        entry.GetProperty("EventKind").GetString().Should().Be(ProcessErrorLog.RefusalEventKind);
    }

    [UnitTheory]
    [InlineData("Production")]
    [InlineData("Development")]
    public void Write_SecretInMessageAndException_IsRedacted(string environmentName)
    {
        const string secret = "Host=db.internal;Password=super-secret-value;Username=honua";

        var output = Write(
            new($"Refused {secret}", ProcessErrorLog.UnhandledErrorEventKind, new InvalidOperationException($"Failed {secret}")),
            ProcessErrorLog.FormatFor(environmentName));

        output.Should().NotContain("super-secret-value").And.Contain("[REDACTED]").And.Contain(nameof(InvalidOperationException));
    }

    [UnitTheory]
    [InlineData("Production")]
    [InlineData(null)]
    public void FormatFor_AnyEnvironmentButDevelopment_IsJson(string? environmentName)
        => ProcessErrorLog.FormatFor(environmentName).Should().Be(ProcessErrorLog.Format.Json);

    [UnitTest]
    public void FormatFor_Development_IsPlainText()
        => ProcessErrorLog.FormatFor("Development").Should().Be(ProcessErrorLog.Format.PlainText);

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public Task RefusedBoot_InProduction_WritesOnlyJsonLines()
        => AssertJsonExitAsync(
            StartWith("HONUA_SURFACE_PLANE", "invalid-plane"), ProcessErrorLog.RefusalEventKind, expectedText: "invalid-plane");

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public Task RefusedBoot_TheTwoEnvironmentVariablesDiffer_UsesTheFormatOfTheHostsEnvironment()
    {
        var start = StartWith("HONUA_SURFACE_PLANE", "invalid-plane");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        return AssertJsonExitAsync(start, ProcessErrorLog.RefusalEventKind, expectedText: "invalid-plane");
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public Task ErrorBeforeTheHostIsBuilt_InProduction_WritesOnlyJsonLines()
    {
        var start = StartWith("ForwardedHeaders__KnownProxies__0", "not-an-address");
        start.Environment["ForwardedHeaders__Enabled"] = "true";
        RefusedBootRun.ConfigureManagedKeys(start);
        return AssertJsonExitAsync(start, ProcessErrorLog.UnhandledErrorEventKind, expectedText: "not-an-address");
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task ErrorWhileTheHostStarts_InProduction_WritesOnlyJsonLines()
    {
        await using var database = new PostgreSqlBuilder()
            .WithImage(PostgresFixture.DefaultImage)
            .WithPassword("Occupied-Port-Db-1a")
            .WithLabel("honua.test.owner", "honua-server")
            .WithLabel("honua.test.run_id", Environment.GetEnvironmentVariable("HONUA_TEST_RUN_ID") ?? "manual")
            .Build();
        await database.StartAsync();
        await using var kms = await TestAwsKmsContainer.StartForHostAsync();
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var start = RefusedBootRun.ProductionServer(database.GetConnectionString(), InheritedKeysToRemove);
        RefusedBootRun.ConfigureManagedKeys(start, kms);
        start.Environment["HONUA_ADMIN_PASSWORD"] = "Occupied-Port-1a";
        start.Environment["ASPNETCORE_URLS"] = $"http://{occupied.LocalEndpoint}";

        await AssertJsonExitAsync(start, ProcessErrorLog.UnhandledErrorEventKind, expectedText: "address already in use");
    }

    private static ProcessStartInfo StartWith(string setting, string value)
    {
        var start = RefusedBootRun.ProductionServer(LoopbackDatabase, InheritedKeysToRemove);
        start.Environment[setting] = value;
        return start;
    }

    private static async Task AssertJsonExitAsync(ProcessStartInfo start, string expectedEventKind, string expectedText)
    {
        var run = await RefusedBootRun.RunAsync(start, TimeSpan.FromMinutes(4));

        run.Exited.Should().BeTrue(run.Tail);
        run.ExitCode.Should().Be(StartupRefusal.ExitCode, run.Tail);
        JsonLines(run.Output).Should().ContainSingle(entry => IsEvent(entry, expectedEventKind), "the output was {0}", run.Tail)
            .Which.GetRawText().Should().Contain(expectedText);
    }

    private static bool IsEvent(JsonElement entry, string eventKind)
        => entry.TryGetProperty("EventKind", out var kind) && kind.GetString() == eventKind;

    private static string Write(ProcessErrorLog.Entry entry, ProcessErrorLog.Format format)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        ProcessErrorLog.Write(writer, entry, format);
        return writer.ToString();
    }

    private static List<JsonElement> JsonLines(string output)
        => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => JsonSerializer.Deserialize<JsonElement>(line))
            .ToList();
}
