// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Import.FileImport;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class AdminUploadMissingStorageTests
{
    [UnitTest]
    public async Task UploadReadEndpoints_WithoutCloudStorageWithProgressStore_ServeFromStoreAndReturn404WhenMissing()
    {
        var stored = UploadProgress.CreateInitial("upload-1", "parcels.geojson", 42) with { TenantId = "tenant-a" };
        var store = CreateStore(stored);
        var scope = CreateScope(store);

        var list = CreateContext(scope, HttpMethods.Get, "upload-1");
        await InvokeAsync("HandleGetActiveUploads", list);
        list.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await ReadBodyAsync(list)).Should().Contain("upload-1");

        var existing = CreateContext(scope, HttpMethods.Get, "upload-1");
        await InvokeAsync("HandleGetUploadProgress", existing);
        existing.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await ReadBodyAsync(existing)).Should().Contain("upload-1");

        var missing = CreateContext(scope, HttpMethods.Get, "missing-upload");
        await InvokeAsync("HandleGetUploadProgress", missing);
        missing.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [UnitTest]
    public async Task CancelUpload_WithoutCloudStorageWithProgressStore_Returns503()
    {
        var stored = UploadProgress.CreateInitial("upload-1", "parcels.geojson", 42) with { TenantId = "tenant-a" };
        var scope = CreateScope(CreateStore(stored));

        var cancel = CreateContext(scope, HttpMethods.Post, "upload-1");
        await InvokeAsync("HandleCancelUpload", cancel);

        cancel.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    public async Task UploadEndpoints_WithoutCloudStorageOrProgressStore_Return503()
    {
        var scope = CreateScope(store: null);

        var list = CreateContext(scope, HttpMethods.Get, "upload-1");
        await InvokeAsync("HandleGetActiveUploads", list);
        list.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

        var progress = CreateContext(scope, HttpMethods.Get, "upload-1");
        await InvokeAsync("HandleGetUploadProgress", progress);
        progress.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

        var cancel = CreateContext(scope, HttpMethods.Post, "upload-1");
        await InvokeAsync("HandleCancelUpload", cancel);
        cancel.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    private static IUploadProgressStore CreateStore(UploadProgress stored)
    {
        var store = Substitute.For<IUploadProgressStore>();
        store.GetActiveUploadsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<UploadProgress>>([stored]));
        store.GetProgressAsync(stored.UploadId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UploadProgress?>(stored));
        store.GetProgressAsync(Arg.Is<string>(id => id != stored.UploadId), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UploadProgress?>(null));
        return store;
    }

    private static TenantScopeFixture CreateScope(IUploadProgressStore? store)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        return new TenantScopeFixture("tenant-a")
        {
            Configure = services =>
            {
                services.AddSingleton(authorization);
                if (store is not null)
                {
                    services.AddSingleton(store);
                }
            }
        };
    }

    private static DefaultHttpContext CreateContext(TenantScopeFixture scope, string method, string uploadId)
    {
        var context = scope.Context("admin");
        context.Request.Method = method;
        context.Request.RouteValues = new RouteValueDictionary { ["uploadId"] = uploadId };
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    private static Task InvokeAsync(string handler, HttpContext context)
        => (Task)typeof(ImportEndpoints).GetMethod(handler, BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [context])!;
}
