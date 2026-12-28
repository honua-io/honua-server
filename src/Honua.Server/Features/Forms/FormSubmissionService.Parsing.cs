// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Honua.Server.Features.Forms;

internal sealed partial class FormSubmissionService
{
    private static async Task<SubmissionParseResult> ReadSubmissionAsync(HttpContext context)
    {
        try
        {
            if (context.Request.HasFormContentType)
            {
                return await ReadMultipartSubmissionAsync(context).ConfigureAwait(false);
            }

            if (context.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
            {
                return new SubmissionParseResult(null, "Content-Type must be application/json or multipart/form-data.", string.Empty, new FormFileCollection());
            }

            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: false);
            var raw = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            return ParseSubmission(raw, new FormFileCollection());
        }
        catch (JsonException)
        {
            return new SubmissionParseResult(null, "Submission JSON was invalid.", string.Empty, new FormFileCollection());
        }
        // A missing multipart boundary (InvalidDataException) or a body that ends before its
        // closing boundary (IOException) is a client fault. Form size limits and request-body
        // limits (BadHttpRequestException) still reach the shared exception mapper for 413.
        catch (Exception ex) when (
            (ex is InvalidDataException && !ex.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
            || (ex is IOException && ex is not BadHttpRequestException))
        {
            return new SubmissionParseResult(null, "Multipart submission could not be read.", string.Empty, new FormFileCollection());
        }
    }

    private static async Task<SubmissionParseResult> ReadMultipartSubmissionAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var submissionJson = form["submission"].ToString();
        if (string.IsNullOrWhiteSpace(submissionJson))
        {
            return new SubmissionParseResult(null, "Multipart submissions must include a 'submission' JSON part.", string.Empty, new FormFileCollection());
        }

        return ParseSubmission(submissionJson, form.Files);
    }

    private static SubmissionParseResult ParseSubmission(string submissionJson, IFormFileCollection files)
    {
        var submission = Encoding.UTF8.GetBytes(submissionJson);
        if (FormSubmissionEntryLimits.FindError(submission) is { } limitError)
        {
            return new SubmissionParseResult(null, limitError, string.Empty, files);
        }

        var request = JsonSerializer.Deserialize(submission, FormPackageJsonContext.Default.FormSubmissionRequest);
        return new SubmissionParseResult(request, null, submissionJson, files);
    }

    private static FormSubmissionRequest ApplyHeaderClientId(FormSubmissionRequest request, HttpContext context)
    {
        if (!string.IsNullOrWhiteSpace(request.ClientId))
        {
            return request;
        }

        var clientId = context.Request.Headers[ClientIdHeader].FirstOrDefault();
        return string.IsNullOrWhiteSpace(clientId)
            ? request
            : CloneRequest(request, clientId);
    }

    private static FormSubmissionRequest CloneRequest(FormSubmissionRequest request, string? clientId = null, FormSubmissionAttachmentDescriptor[]? attachments = null)
        => new()
        {
            IdempotencyKey = request.IdempotencyKey,
            FormVersion = request.FormVersion,
            Operation = request.Operation,
            TargetFeatureId = request.TargetFeatureId,
            ClientId = clientId ?? request.ClientId,
            SubmittedAt = request.SubmittedAt,
            Values = request.Values,
            Geometry = request.Geometry,
            Attachments = attachments ?? request.Attachments,
            RepeatRowIds = request.RepeatRowIds
        };

    private static FormSubmissionRequest NormalizeAttachmentDescriptors(
        FormSubmissionRequest request,
        IFormFileCollection files)
    {
        if (request.Attachments.Length == 0 || files.Count == 0)
        {
            return request;
        }

        var (byPartName, duplicatePartNames) = BuildFilePartLookup(files);
        var normalized = new FormSubmissionAttachmentDescriptor[request.Attachments.Length];
        for (var i = 0; i < request.Attachments.Length; i++)
        {
            var descriptor = request.Attachments[i];
            var partName = descriptor.PartName;
            normalized[i] = !string.IsNullOrWhiteSpace(partName) &&
                !duplicatePartNames.Contains(partName) &&
                byPartName.TryGetValue(partName, out var file)
                ? new FormSubmissionAttachmentDescriptor
                {
                    ClientAttachmentId = descriptor.ClientAttachmentId,
                    FieldId = descriptor.FieldId,
                    PartName = descriptor.PartName,
                    Filename = string.IsNullOrWhiteSpace(descriptor.Filename) ? file.FileName : descriptor.Filename,
                    ContentType = string.IsNullOrWhiteSpace(descriptor.ContentType) ? file.ContentType : descriptor.ContentType,
                    SizeBytes = file.Length,
                    Sha256 = descriptor.Sha256,
                    RepeatFieldId = descriptor.RepeatFieldId,
                    RepeatRowId = descriptor.RepeatRowId
                }
                : descriptor;
        }

        return CloneRequest(request, attachments: normalized);
    }

    private static UnifiedEditRequest BuildEditRequest(
        FormPackageDocument package,
        FormSubmissionRequest request,
        MetadataV2Object resource)
    {
        var attributes = BuildAttributes(package, request, resource);
        var geometry = BuildGeometryWkb(request.Geometry, resource);
        return request.Operation.ToLowerInvariant() switch
        {
            FormSubmissionOperations.Create => UnifiedEditRequest.WithCreates(
                ImmutableArray.Create(EditFeature.ForCreate(geometry, attributes))),
            FormSubmissionOperations.Update => UnifiedEditRequest.WithUpdates(
                ImmutableArray.Create(EditFeature.ForUpdate(request.TargetFeatureId!.Value, geometry, attributes, EditUpdateMode.Partial))),
            FormSubmissionOperations.Delete => UnifiedEditRequest.WithDeletes(ImmutableArray.Create(request.TargetFeatureId!.Value)),
            _ => UnifiedEditRequest.WithCreates(ImmutableArray<EditFeature>.Empty)
        };
    }

    private static ImmutableDictionary<string, object?> BuildAttributes(
        FormPackageDocument package,
        FormSubmissionRequest request,
        MetadataV2Object resource)
    {
        var targetFields = resource.SchemaFields.ToDictionary(static field => field.Name, StringComparer.OrdinalIgnoreCase);
        var builder = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in package.Fields)
        {
            if (string.IsNullOrWhiteSpace(field.FieldId) ||
                string.IsNullOrWhiteSpace(field.TargetField) ||
                !request.Values.TryGetValue(field.FieldId, out var value) ||
                !targetFields.TryGetValue(field.TargetField, out var targetField) ||
                IsGeometryField(targetField) ||
                IsAttachmentField(field))
            {
                continue;
            }

            builder[field.TargetField] = ConvertJsonValue(value, targetField.Type);
        }

        if (FormXlsFormExpressions.IsEnabled(package))
        {
            foreach (var section in package.Sections.Where(static section => section.Repeatable))
            {
                if (section.SectionId is { } id && request.Values.TryGetValue(id, out var rows) &&
                    targetFields.TryGetValue(id, out var targetField))
                {
                    builder[targetField.Name] = rows.GetString();
                }
            }
        }

        return builder.ToImmutable();
    }

    // Exact types (TimestampOffset, Decimal) are stored as canonical text, which the package validator
    // has already parsed; a JSON number keeps its own digits.
    internal static object? ConvertJsonValue(JsonElement value, MetadataV2FieldType fieldType)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return fieldType switch
        {
            MetadataV2FieldType.Decimal when value.ValueKind == JsonValueKind.Number
                => ExactAttributeValues.FormatDecimalNumber(value) ?? value.GetRawText(),
            MetadataV2FieldType.String or MetadataV2FieldType.Uuid or MetadataV2FieldType.Time
                or MetadataV2FieldType.TimestampOffset or MetadataV2FieldType.Decimal => value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(),
            MetadataV2FieldType.Integer => value.GetInt32(),
            MetadataV2FieldType.BigInteger => value.GetInt64(),
            MetadataV2FieldType.Double => value.GetDouble(),
            MetadataV2FieldType.Float => value.GetSingle(),
            MetadataV2FieldType.Boolean => value.GetBoolean(),
            MetadataV2FieldType.Date or MetadataV2FieldType.DateTime => value.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp)
                    ? timestamp
                    : value.GetString(),
            MetadataV2FieldType.Json => value.GetRawText(),
            _ => value.GetRawText()
        };
    }

    private static byte[]? BuildGeometryWkb(JsonElement? geometry, MetadataV2Object resource)
    {
        if (geometry is null)
        {
            return null;
        }

        var element = geometry.Value;
        if (!element.TryGetProperty("x", out var x) || !element.TryGetProperty("y", out var y))
        {
            return null;
        }

        if (!FormPackageValidator.TryReadFiniteDouble(x, out var longitude) || !FormPackageValidator.TryReadFiniteDouble(y, out var latitude))
        {
            return null;
        }

        var srid = resource.Spatial?.SpatialReference?.ResolveSrid() ?? 4326;
        var point = new GeometryFactory(new PrecisionModel(), srid)
            .CreatePoint(new Coordinate(longitude, latitude));
        point.SRID = srid;
        return new GeometryWkbWriter { EmbedsSrid = true }.Write(point);
    }

    private static bool IsGeometryField(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography;

    private static long? ResolveTargetFeatureId(FormSubmissionRequest request, FeatureEditResult editResult)
    {
        if (OperationEquals(request.Operation, FormSubmissionOperations.Create))
        {
            if (!editResult.CreatedIds.IsDefaultOrEmpty)
            {
                return editResult.CreatedIds[0];
            }

            if (!editResult.CreateResults.IsDefaultOrEmpty)
            {
                return editResult.CreateResults[0].ObjectId;
            }
        }

        return request.TargetFeatureId;
    }

    private static bool ShouldUploadAttachments(FormSubmissionRequest request, FeatureEditResult editResult)
        => editResult.IsSuccess &&
           request.Attachments.Length > 0 &&
           !OperationEquals(request.Operation, FormSubmissionOperations.Delete);

    private static bool IsAttachmentField(FormFieldDefinition field)
        => string.Equals(field.Type, "attachment", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(field.Type, "media", StringComparison.OrdinalIgnoreCase);
}
