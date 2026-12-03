// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Honua.Server.Features.Infrastructure.Validation;

namespace Honua.Server.Features.Admin;

// One wording for data-annotation failures on admin request bodies.
internal static class AdminRequestValidation
{
    internal static string? DataAnnotationError<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] TRequest>(TRequest request)
        where TRequest : notnull
    {
        var validationResults = new List<ValidationResult>();
        return TrimSafeDataAnnotationValidator.TryValidate(request, validationResults)
            ? null
            : $"Validation failed: {string.Join(", ", validationResults.Select(r => r.ErrorMessage))}";
    }
}
