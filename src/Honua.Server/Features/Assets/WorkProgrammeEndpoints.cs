// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Asp.Versioning.Builder;
using Honua.Core.Features.Assets;
using Honua.Infrastructure.Authentication;

namespace Honua.Server.Features.Assets;

internal static class WorkProgrammeEndpoints
{
    private const int MaxPreviewCycles = 366;

    public static IEndpointRouteBuilder MapWorkProgrammeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var programmes = endpoints.MapGroup("/api/v{version:apiVersion}/admin/work-programmes")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Assets")
            .RequireAdminAuthorization();

        MapPreviewRoute(programmes);
        return endpoints;
    }

    private static void MapPreviewRoute(IVersionedEndpointRouteBuilder programmes)
    {
        programmes.MapPost("/preview", static (HttpContext context, CancellationToken cancellationToken) => HandlePreview(context, cancellationToken))
            .WithName("PreviewWorkProgrammeSchedule")
            .WithSummary("Preview scheduled cycles for a recurring due-date work programme.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Post]))
            .Accepts<WorkProgrammePreviewRequest>("application/json")
            .Produces<WorkProgrammePreview>()
            .Produces<AssetValidationProblem>(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> HandlePreview(HttpContext context, CancellationToken cancellationToken)
    {
        AssetCommandHttp.ApplyNoStore(context.Response);
        var request = await AssetCommandHttp.ReadAsync(context, AssetsJsonContext.Default.WorkProgrammePreviewRequest)
            .ConfigureAwait(false);
        if (request is null)
        {
            return AssetCommandHttp.Rejected(context, "body", "Request body must be valid JSON.");
        }

        var errors = ValidatePreviewRequest(request);
        if (errors.Count > 0)
        {
            return AssetCommandHttp.Rejected(context, errors);
        }

        try
        {
            var window = new WorkProgrammeWindow(request.StartUtc, request.EndUtc, request.MaxCycles);
            var generated = WorkProgrammeCalendar.GenerateDueDateCycles(request.Schedule, window, cancellationToken);
            return Results.Json(BuildPreview(request, generated), AssetsJsonContext.Default.WorkProgrammePreview);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return AssetCommandHttp.Rejected(context, "schedule", "Unable to compute schedule cycles for the requested window.");
        }
    }

    private static WorkProgrammePreview BuildPreview(WorkProgrammePreviewRequest request, WorkProgrammeCycleWindow generated)
    {
        var asOf = DateTimeOffset.UtcNow;
        var missed = generated.Cycles.Count(cycle => cycle.DueAtUtc < asOf);
        return new WorkProgrammePreview
        {
            ProgrammeId = request.ProgrammeId ?? Guid.Empty,
            ExpectedVersion = request.ExpectedVersion,
            AsOfUtc = asOf,
            ScheduledCycles = generated.Cycles,
            MissedCycleCount = missed,
            Truncated = generated.Truncated,
            Warnings = generated.Truncated ? ["Preview truncated at maxCycles."] : [],
        };
    }

    private static List<AssetFieldError> ValidatePreviewRequest(WorkProgrammePreviewRequest request)
    {
        var errors = new List<AssetFieldError>();
        if (request.EndUtc < request.StartUtc)
        {
            errors.Add(new AssetFieldError("endUtc", "endUtc must be on or after startUtc."));
        }

        if (request.MaxCycles is < 1 or > MaxPreviewCycles)
        {
            errors.Add(new AssetFieldError("maxCycles", $"maxCycles must be between 1 and {MaxPreviewCycles}."));
        }

        errors.AddRange(WorkProgrammeCalendar.Validate(request.Schedule));
        if (string.Equals(request.Schedule.Mode, WorkProgrammeMode.Completion, StringComparison.Ordinal))
        {
            errors.Add(new AssetFieldError("mode", "Only due_date schedules can be previewed without a completion timestamp."));
        }

        return errors;
    }
}
