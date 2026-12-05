// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Licensing;

public sealed class LicenseOperationMiddlewareTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Tier", "Fast")]
    public async Task ExpiryDuringRead_NeverCompletesDataResponse(bool honorCancellation)
    {
        using var expiry = new CancellationTokenSource();
        var policy = Substitute.For<ILicenseOperationPolicy>();
        policy.OperationCancellation.Returns(expiry.Token);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(policy);
        await using var app = builder.Build();
        app.UseMiddleware<LicenseOperationMiddleware>();
        app.MapGet("/existing", (HttpContext context) =>
        {
            expiry.Cancel();
            if (honorCancellation)
            {
                context.RequestAborted.ThrowIfCancellationRequested();
            }
            return Results.Text("must-not-complete");
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        if (!honorCancellation)
        {
            // The transport has entered header transmission before invoking OnStarting.
            // Its cancellation must abort the response rather than expose the late data.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/existing"));
            return;
        }

        using var response = await client.GetAsync("/existing");

        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Renew", body, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-complete", body, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task ExpiredGrpcRead_ReturnsFailedPreconditionWithoutExecutingHandler()
    {
        var policy = Substitute.For<ILicenseOperationPolicy>();
        policy.IsBlocked.Returns(true);
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/grpc";
        var executed = false;
        var middleware = new LicenseOperationMiddleware(_ => { executed = true; return Task.CompletedTask; });

        await middleware.InvokeAsync(context, policy);

        Assert.False(executed);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("9", context.Response.Headers["grpc-status"]);
        Assert.Contains("Renew", context.Response.Headers["grpc-message"].ToString(), StringComparison.Ordinal);
        Assert.Equal(0, context.Response.ContentLength);
    }

    [Theory]
    [InlineData(HonuaEdition.Pro)]
    [InlineData(HonuaEdition.Enterprise)]
    [InlineData(HonuaEdition.Community)]
    [Trait("Tier", "Fast")]
    public async Task ExistingData_ReadAndExport_StopAtPaidExpiryOnly(HonuaEdition edition)
    {
        var clock = new TransitionClock();
        var license = LicenseTestSupport.CreateSignedLicense(edition, clock.GetUtcNow().AddMinutes(2));
        using var policy = new FileBackedLicenseService(Options.Create(new LicenseOptions
        {
            Edition = edition,
            LicenseContent = Encoding.UTF8.GetString(license.LicenseData),
            TrustedKeys = new() { [LicenseTestSupport.KeyId] = license.PublicKeySetting }
        }), new MlDsaLicenseSignatureVerifier(), NullLogger<FileBackedLicenseService>.Instance, timeProvider: clock);
        await policy.StartAsync(CancellationToken.None);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ILicenseOperationPolicy>(policy);
        await using var app = builder.Build();
        app.UseMiddleware<LicenseOperationMiddleware>();
        var reads = 0;
        app.MapGet("/existing", () => { reads++; return Results.Text("persisted-feature"); });
        app.MapPost("/exports", () => { reads++; return Results.Text("existing-export"); });
        app.MapGet("/api/v1/admin/license/status", () => Results.Text("license-recovery"));
        await app.StartAsync();
        using var client = app.GetTestClient();
        Assert.Equal("persisted-feature", await client.GetStringAsync("/existing"));
        using var beforeExport = await client.PostAsync("/exports", null);
        Assert.Equal("existing-export", await beforeExport.Content.ReadAsStringAsync());

        clock.Advance(TimeSpan.FromMinutes(2));
        using var read = await client.GetAsync("/existing");
        using var export = await client.PostAsync("/exports", null);
        var expected = edition == HonuaEdition.Community ? HttpStatusCode.OK : HttpStatusCode.PaymentRequired;
        Assert.Equal(expected, read.StatusCode);
        Assert.Equal(expected, export.StatusCode);
        Assert.Equal(edition == HonuaEdition.Community ? 4 : 2, reads);
        Assert.Equal("license-recovery", await client.GetStringAsync("/api/v1/admin/license/status"));
        await policy.StopAsync(CancellationToken.None);
    }

    [UnitTest]
    public async Task ActiveGracePeriod_AdmitsRequestsWithWarningTelemetryAndDeniesAfterExpiry()
    {
        var clock = new TransitionClock();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Join(directory.FullName, "license.honua-license.json");
        try
        {
            using var policy = await StartFilePolicyInGraceAsync(path, clock);
            using var metrics = new LicenseMiddlewareMetricsProbe();
            var middlewareLogger = CreateMockMiddlewareLogger();
            var executed = 0;
            var middleware = new LicenseOperationMiddleware(
                _ => { executed++; return Task.CompletedTask; },
                middlewareLogger,
                clock);

            await AssertGraceRequestAdmittedAsync(middleware, policy, () => executed);
            Assert.Contains(10023, GetLoggedEventIds(middlewareLogger));
            Assert.True(metrics.Admitted >= 1);

            clock.Advance(TimeSpan.FromHours(24));
            Assert.True(policy.IsBlocked);
            await AssertRequestsDeniedAsync(middleware, policy, () => executed);
            Assert.True(metrics.Denied >= 2);
            await policy.StopAsync(CancellationToken.None);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task AssertGraceRequestAdmittedAsync(
        LicenseOperationMiddleware middleware,
        ILicenseOperationPolicy policy,
        Func<int> executedCount)
    {
        var httpGrace = CreateHttpContext("/ogc/features/collections");
        await middleware.InvokeAsync(httpGrace, policy);
        Assert.Equal(1, executedCount());
        Assert.Equal(StatusCodes.Status200OK, httpGrace.Response.StatusCode);
    }

    private static async Task AssertRequestsDeniedAsync(
        LicenseOperationMiddleware middleware,
        ILicenseOperationPolicy policy,
        Func<int> executedCount)
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var responseBody = new MemoryStream();
        var httpDenied = CreateHttpContext("/ogc/features/collections");
        httpDenied.RequestServices = services;
        httpDenied.Response.Body = responseBody;
        await middleware.InvokeAsync(httpDenied, policy);
        Assert.Equal(1, executedCount());
        Assert.Equal(StatusCodes.Status402PaymentRequired, httpDenied.Response.StatusCode);

        var grpcDenied = CreateHttpContext("/honua.FeatureService/Query", "application/grpc");
        grpcDenied.RequestServices = services;
        await middleware.InvokeAsync(grpcDenied, policy);
        Assert.Equal(1, executedCount());
        Assert.Equal("9", grpcDenied.Response.Headers["grpc-status"]);
    }

    private static async Task<FileBackedLicenseService> StartFilePolicyInGraceAsync(string path, TransitionClock clock)
    {
        var license = LicenseTestSupport.CreateSignedLicense(HonuaEdition.Pro, clock.GetUtcNow().AddDays(10));
        await File.WriteAllBytesAsync(path, license.LicenseData);
        var policy = new FileBackedLicenseService(
            Options.Create(new LicenseOptions
            {
                Edition = HonuaEdition.Pro,
                LicensePath = path,
                GracePeriodHours = 24,
                EnableHotReloadWatcher = false,
                TrustedKeys = new() { [LicenseTestSupport.KeyId] = license.PublicKeySetting },
            }),
            new MlDsaLicenseSignatureVerifier(),
            NullLogger<FileBackedLicenseService>.Instance,
            timeProvider: clock);
        await policy.StartAsync(CancellationToken.None);
        File.Delete(path);
        await policy.RevalidateAsync(CancellationToken.None);
        Assert.True(policy.InGracePeriod);
        return policy;
    }

    private static DefaultHttpContext CreateHttpContext(string path, string? contentType = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.ContentType = contentType;
        return context;
    }

    private static ILogger<LicenseOperationMiddleware> CreateMockMiddlewareLogger()
    {
        var logger = Substitute.For<ILogger<LicenseOperationMiddleware>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static int[] GetLoggedEventIds(ILogger<LicenseOperationMiddleware> logger)
        => logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments()[1])
            .OfType<EventId>()
            .Select(id => id.Id)
            .ToArray();

    private sealed class LicenseMiddlewareMetricsProbe : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _admitted;
        private long _denied;

        public LicenseMiddlewareMetricsProbe()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name is LicenseTelemetry.Metrics.GraceRequestsAdmitted or LicenseTelemetry.Metrics.RequestsDenied)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
            {
                if (instrument.Name == LicenseTelemetry.Metrics.GraceRequestsAdmitted)
                {
                    Interlocked.Add(ref _admitted, measurement);
                }
                else if (instrument.Name == LicenseTelemetry.Metrics.RequestsDenied)
                {
                    Interlocked.Add(ref _denied, measurement);
                }
            });
            _listener.Start();
        }

        public long Admitted => Interlocked.Read(ref _admitted);

        public long Denied => Interlocked.Read(ref _denied);

        public void Dispose() => _listener.Dispose();
    }
}
