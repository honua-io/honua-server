// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Forms.Packages;

namespace Honua.Server.Features.Tasks;

internal sealed class WorkTaskCompletionFormValidator(IFormPackageStore forms, FormPackageValidator validator)
{
    public async Task<AssetFieldError[]> ValidateAsync(
        WorkTaskCompletionRequest request,
        WorkTask task,
        CancellationToken cancellationToken)
    {
        if (request.Form != task.Form)
        {
            return [new AssetFieldError("form", "The completion must reference the task's pinned form version.")];
        }

        var package = await forms.GetVersionAsync(task.Form.FormId, task.Form.Version, cancellationToken).ConfigureAwait(false);
        if (package is null)
        {
            return [new AssetFieldError("form", "The pinned form version is unavailable.")];
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (request.Answers is { } answers)
        {
            foreach (var property in answers.EnumerateObject())
            {
                values[property.Name] = property.Value;
            }
        }

        // Completion records answers, while the task's existing geometry and feature remain unchanged.
        var validation = await validator.ValidateAnswersAsync(package, values, cancellationToken).ConfigureAwait(false);
        return validation.Issues
            .Where(issue => string.Equals(issue.Severity, "error", StringComparison.OrdinalIgnoreCase))
            .Select(issue => new AssetFieldError(issue.FieldId is { } field ? $"answers.{field}" : "answers", issue.Message))
            .ToArray();
    }
}
