// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FieldWorkflows.Export;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.FieldWorkflows.Export;

internal static class FieldExportEndpoints
{
    public static IEndpointRouteBuilder MapFieldExportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var serviceInspector = endpoints.ServiceProvider.GetService<IServiceProviderIsService>();
        if (serviceInspector is not null && !serviceInspector.IsService(typeof(IFieldExportStore)))
        {
            return endpoints;
        }

        var admin = endpoints.MapGroup("/api/v{version:apiVersion}/admin/field-workflows/exports")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "FieldWorkflows")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority()
            .AddEndpointFilter(static (invocationContext, next) =>
                AdminDataReadAuthority.RequireEveryLayer(invocationContext.HttpContext) is { } denied
                    ? ValueTask.FromResult<object?>(denied)
                    : next(invocationContext));

        admin.MapPost("", HandleCreate)
            .WithName("CreateFieldExport")
            .WithSummary("Generate a field export package over selected projects/forms/date-ranges/review-states (GeoJSON or CSV).")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Post]))
            .Produces(StatusCodes.Status200OK, contentType: "application/geo+json")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        admin.MapGet("", HandleList)
            .WithName("ListFieldExports")
            .WithSummary("List previously generated field export packages (audit trail).")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<FieldExportRecordListResult>();

        return endpoints;
    }

    private static Task<IResult> HandleCreate(
        HttpContext context,
        [FromServices] FieldExportService service)
        => service.CreateAsync(context);

    private static Task<IResult> HandleList(
        HttpContext context,
        [FromServices] FieldExportService service)
        => service.ListAsync(context);
}
