using Microsoft.Build.Utilities;

namespace Typewriter.Buildalyzer;

/// <summary>
/// Finds the MSBuild.exe that Buildalyzer would find, without searching every folder of every Visual Studio installation.
/// </summary>
internal static class FrameworkMsBuildLocator
{
    private const string FileName = "MSBuild.exe";

    public static string? FindPath()
    {
        var path = ToolLocationHelper.GetPathToBuildToolsFile(fileName: FileName, toolsVersion: ToolLocationHelper.CurrentToolsVersion);
        return string.IsNullOrEmpty(value: path)
            ? FindLatest(
                programFilesPaths:
                [
                    Environment.GetFolderPath(folder: Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(folder: Environment.SpecialFolder.ProgramFiles),
                ])
            : path;
    }

    internal static string? FindLatest(IEnumerable<string> programFilesPaths) =>
        programFilesPaths
            .Where(predicate: path => !string.IsNullOrEmpty(value: path))
            .Select(selector: path => new DirectoryInfo(path: Path.Combine(path1: path, path2: "Microsoft Visual Studio")))
            .SelectMany(selector: GetDirectories)
            .SelectMany(selector: GetDirectories)
            .SelectMany(selector: edition => GetDirectories(directory: new DirectoryInfo(path: Path.Combine(path1: edition.FullName, path2: "MSBuild"))))
            .Select(selector: version => new DirectoryInfo(path: Path.Combine(path1: version.FullName, path2: "Bin")))
            .Where(predicate: bin => bin.Exists)
            .SelectMany(selector: bin => GetDirectories(directory: bin).Append(element: bin))
            .SelectMany(selector: directory => directory.GetFiles(searchPattern: FileName))
            .OrderByDescending(keySelector: file => file.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;

    private static DirectoryInfo[] GetDirectories(DirectoryInfo directory) =>
        directory.Exists ? directory.GetDirectories() : [];
}
