// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Honua.Geoprocessing.Release;

internal static partial class LockPatterns
{
    public static readonly Regex Sha256 = Sha256Regex();
    public static readonly Regex SemVer = SemVerRegex();
    public static readonly Regex ProcessName = ProcessNameRegex();
    public static readonly Regex Repository = RepositoryRegex();
    public static readonly Regex GitSha = GitShaRegex();
    public static readonly Regex DescriptorPath = DescriptorPathRegex();
    public static readonly Regex ImageReference = ImageReferenceRegex();
    public static readonly Regex WorkflowVersion = WorkflowVersionRegex();
    public static readonly Regex ConfigurationName = ConfigurationNameRegex();
    public static readonly Regex ConfigurationReference = ConfigurationReferenceRegex();
    public static readonly Regex JobDefinitionName = JobDefinitionNameRegex();
    public static readonly Regex ArtifactName = ArtifactNameRegex();

    public static bool TryParseGeneratedAt(string value, out DateTimeOffset instant)
        => DateTimeOffset.TryParseExact(value,
            ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out instant);

    [GeneratedRegex("^sha256:[0-9a-f]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex("^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVerRegex();

    [GeneratedRegex("^[a-z][a-z0-9-]{1,62}$")]
    private static partial Regex ProcessNameRegex();

    [GeneratedRegex("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepositoryRegex();

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex GitShaRegex();

    [GeneratedRegex("^[^ ]+\\.ya?ml$")]
    private static partial Regex DescriptorPathRegex();

    [GeneratedRegex("^[a-z0-9.-]+(:[0-9]+)?/[a-z0-9._/-]+@sha256:[0-9a-f]{64}$")]
    private static partial Regex ImageReferenceRegex();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex WorkflowVersionRegex();

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,63}$")]
    private static partial Regex ConfigurationNameRegex();

    [GeneratedRegex("^(aws:secretsmanager:|azure:keyvault:|ref:)[^ ]+$")]
    private static partial Regex ConfigurationReferenceRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$")]
    private static partial Regex JobDefinitionNameRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex ArtifactNameRegex();
}
