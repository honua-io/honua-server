// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;

namespace Honua.Core.Features.Security;

public static class UploadFileNameSanitizer
{
    public const int MaxLength = 200;

    private static readonly SearchValues<char> PathSeparators = SearchValues.Create(['/', '\\']);

    public static string Sanitize(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "unnamed_file";
        }

        var cleaned = new string(fileName.Where(c => c != '\0' && !char.IsControl(c)).ToArray());
        var baseName = GetBaseFileName(cleaned);
        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = new string(baseName.Where(c => IsAllowedFileNameChar(c, invalidChars)).ToArray());

        while (sanitized.Contains("..", StringComparison.Ordinal))
        {
            sanitized = sanitized.Replace("..", ".", StringComparison.Ordinal);
        }

        sanitized = sanitized.Trim('.');
        if (sanitized.Length > MaxLength)
        {
            sanitized = TruncatePreservingExtension(sanitized);
        }

        return string.IsNullOrWhiteSpace(sanitized) ? "sanitized_file" : sanitized;
    }

    private static string GetBaseFileName(string fileName)
    {
        var lastSeparator = fileName.AsSpan().LastIndexOfAny(PathSeparators);
        return lastSeparator >= 0 ? fileName[(lastSeparator + 1)..] : fileName;
    }

    private static bool IsAllowedFileNameChar(char character, char[] invalidChars)
        => character >= 32
           && !invalidChars.Contains(character)
           && character is not ('<' or '>' or '"' or '\'' or ':' or '|' or '?' or '*');

    private static string TruncatePreservingExtension(string sanitized)
    {
        var extension = Path.GetExtension(sanitized);
        if (extension.Length >= MaxLength)
        {
            return sanitized[..MaxLength].TrimEnd('.');
        }

        var stem = Path.GetFileNameWithoutExtension(sanitized);
        var maxStemLength = Math.Max(0, Math.Min(MaxLength - extension.Length, stem.Length));
        return stem[..maxStemLength] + extension;
    }
}
