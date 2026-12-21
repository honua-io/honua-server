// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geoprocessing.Cli.Release;

internal sealed record GpReleaseFile(string Relative, string Absolute);

internal sealed record GpReleaseIncludeRoot(string Entry, string Absolute, IReadOnlyList<GpReleaseFile> Files);

internal sealed record GitIndex(string Directory, IReadOnlySet<string> TrackedFiles, IReadOnlyList<string> Submodules);

internal static class GpReleaseCommittedFiles
{
    private const int MaximumListedPaths = 8;

    public static List<GpReleaseFile> Select(IReadOnlyList<GpReleaseIncludeRoot> roots, GitIndex? index, List<string> errors)
    {
        if (index is null)
        {
            errors.Add("git ls-files failed; the files the commit tracks cannot be listed");
            return [];
        }

        var committed = new SortedDictionary<string, GpReleaseFile>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            ReportSubmodules(root, index, errors);
            var tracked = root.Files.Where(file => index.TrackedFiles.Contains(file.Absolute)).ToList();
            if (tracked.Count == 0 && root.Files.Count > 0)
            {
                errors.Add($"artifacts.include entry '{root.Entry}' has no files tracked by git; commit them or remove the entry: "
                    + string.Join(", ", root.Files.Take(MaximumListedPaths).Select(file => file.Relative)));
            }

            foreach (var file in tracked)
            {
                committed[file.Relative] = file;
            }
        }

        if (committed.Count == 0)
        {
            errors.Add("the release artifact would be empty; check artifacts.include");
        }

        return committed.Values.ToList();
    }

    private static void ReportSubmodules(GpReleaseIncludeRoot root, GitIndex index, List<string> errors)
    {
        foreach (var submodule in index.Submodules.Where(submodule => GpReleaseBuilder.IsWithin(root.Absolute, submodule)))
        {
            errors.Add($"artifacts.include entry '{root.Entry}' reaches git submodule '{Path.GetRelativePath(index.Directory, submodule)}'; "
                + "submodule files are not packed, so vendor them or remove the entry");
        }
    }
}
