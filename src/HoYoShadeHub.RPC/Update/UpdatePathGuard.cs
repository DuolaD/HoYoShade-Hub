using System;
using System.IO;

namespace HoYoShadeHub.RPC.Update;

/// <summary>
/// Range checks for paths and file names that come from update metadata (release info and manifests).
/// The metadata is not signed and the RPC process runs as administrator, so a path such as
/// <c>..\..\x</c> or an absolute path must never reach the file system.
/// </summary>
public static class UpdatePathGuard
{

    /// <summary>
    /// Combines <paramref name="root"/> with a relative path from update metadata and returns the full path.
    /// Throws <see cref="InvalidDataException"/> unless the result is strictly inside <paramref name="root"/>.
    /// </summary>
    /// <param name="root">The folder the path must stay in.</param>
    /// <param name="relativePath">The relative path from the metadata; sub-folders are allowed.</param>
    /// <param name="description">What the value is, for the error message.</param>
    public static string GetPathInside(string root, string? relativePath, string description)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) || relativePath.Contains(':'))
        {
            throw Invalid(description, relativePath);
        }
        string rootFull = Path.GetFullPath(root);
        if (!Path.EndsInDirectorySeparator(rootFull))
        {
            rootFull += Path.DirectorySeparatorChar;
        }
        string fullPath = Path.GetFullPath(Path.Combine(rootFull, relativePath));
        if (!fullPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || fullPath.Length == rootFull.Length)
        {
            throw Invalid(description, relativePath);
        }
        return fullPath;
    }


    /// <summary>
    /// Returns <paramref name="fileName"/> if it is a plain file name (no folder, drive, stream or invalid characters);
    /// otherwise throws <see cref="InvalidDataException"/>.
    /// </summary>
    /// <param name="fileName">The file name from the metadata.</param>
    /// <param name="description">What the value is, for the error message.</param>
    public static string GetFileNameOnly(string? fileName, string description)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName is "." or ".."
            || Path.GetFileName(fileName) != fileName
            || fileName.Contains(':')
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw Invalid(description, fileName);
        }
        return fileName;
    }


    private static InvalidDataException Invalid(string description, string? value)
    {
        return new InvalidDataException($"Update metadata contains an invalid {description}: \"{value}\". The update was stopped.");
    }

}
