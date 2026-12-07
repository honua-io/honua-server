// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Core.Features.Forms.Packages;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.General,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FormPackageDocument))]
[JsonSerializable(typeof(FormTargetDefinition))]
[JsonSerializable(typeof(FormSectionDefinition))]
[JsonSerializable(typeof(FormFieldDefinition))]
[JsonSerializable(typeof(FormFieldDomainDefinition))]
[JsonSerializable(typeof(FormDomainChoice))]
[JsonSerializable(typeof(FormValidationRule))]
[JsonSerializable(typeof(FormConditionalRule))]
[JsonSerializable(typeof(FormSubmitPolicy))]
[JsonSerializable(typeof(FormAttachmentPolicy))]
[JsonSerializable(typeof(FormFieldAttachmentPolicy))]
[JsonSerializable(typeof(FormPrivacyPolicy))]
[JsonSerializable(typeof(FormOfflinePolicy))]
[JsonSerializable(typeof(FormProvenanceRef))]
[JsonSerializable(typeof(FormPackageVersion))]
[JsonSerializable(typeof(FormPackageVersion[]))]
[JsonSerializable(typeof(FormPackageSummary))]
[JsonSerializable(typeof(FormPackageSummary[]))]
[JsonSerializable(typeof(FormPackageValidationResult))]
[JsonSerializable(typeof(FormValidationIssue))]
[JsonSerializable(typeof(FormValidationIssue[]))]
[JsonSerializable(typeof(FormSubmissionRequest))]
[JsonSerializable(typeof(FormSubmissionAttachmentDescriptor))]
[JsonSerializable(typeof(FormSubmissionAttachmentDescriptor[]))]
[JsonSerializable(typeof(FormSubmissionResponse))]
[JsonSerializable(typeof(FormEditOutcome))]
[JsonSerializable(typeof(FormSubmissionAttachmentOutcome))]
[JsonSerializable(typeof(FormSubmissionAttachmentOutcome[]))]
[JsonSerializable(typeof(FormSubmissionRetryGuidance))]
[JsonSerializable(typeof(FormOfflinePolicyResponse))]
[JsonSerializable(typeof(FormCompatibilityManifest))]
[JsonSerializable(typeof(FormMigrationSignal))]
[JsonSerializable(typeof(FormMigrationSignal[]))]
[JsonSerializable(typeof(FormLink))]
[JsonSerializable(typeof(FormLink[]))]
[JsonSerializable(typeof(FormSubmissionRecord))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(List<Dictionary<string, JsonElement>>))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class FormPackageJsonContext : JsonSerializerContext
{
}
