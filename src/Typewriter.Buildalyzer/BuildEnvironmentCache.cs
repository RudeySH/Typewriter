using System.Collections.Concurrent;
using Buildalyzer;
using Buildalyzer.Construction;
using Buildalyzer.Environment;

namespace Typewriter.Buildalyzer;

internal sealed class BuildEnvironmentCache
{
    private readonly ConcurrentDictionary<EnvironmentKey, Lazy<BuildEnvironment>> _environments = new();

    public BuildEnvironment GetEnvironment(
        IProjectAnalyzer analyzer,
        string? targetFramework,
        EnvironmentOptions options)
    {
        var projectFile = analyzer.ProjectFile;
        targetFramework = string.IsNullOrWhiteSpace(value: targetFramework) ? null : targetFramework;
        var key = new EnvironmentKey(
            RequiresNetFramework: projectFile.RequiresNetFramework,
            UsesSdk: projectFile.UsesSdk,
            TargetFrameworks: targetFramework ?? string.Join(separator: ';', value: projectFile.TargetFrameworks),
            GlobalJsonPath: FindGlobalJson(projectPath: projectFile.Path));

        // Buildalyzer searches for MSBuild or runs "dotnet --info" for every environment it creates.
        var environment = _environments.GetOrAdd(
            key: key,
            valueFactory: _ => new Lazy<BuildEnvironment>(valueFactory: () => CreateEnvironment(analyzer: analyzer, targetFramework: targetFramework))).Value;

        return new BuildEnvironment(
            designTime: options.DesignTime,
            restore: options.Restore,
            targetsToBuild: [.. options.TargetsToBuild],
            msBuildExePath: environment.MsBuildExePath,
            dotnetExePath: environment.DotnetExePath,
            arguments: options.Arguments,
            additionalGlobalProperties: Merge(first: environment.GlobalProperties, second: options.GlobalProperties),
            additionalEnvironmentVariables: Merge(first: environment.EnvironmentVariables, second: options.EnvironmentVariables),
            workingDirectory: options.WorkingDirectory);
    }

    internal static bool RequiresFrameworkMsBuild(
        IProjectFile projectFile,
        string? targetFramework) =>
        projectFile.RequiresNetFramework
        || (projectFile.UsesSdk
            && (targetFramework is null ? projectFile.TargetFrameworks : [targetFramework]).All(predicate: IsNetFramework));

    private static BuildEnvironment CreateEnvironment(
        IProjectAnalyzer analyzer,
        string? targetFramework)
    {
        var options = new EnvironmentOptions();
        if (RequiresFrameworkMsBuild(projectFile: analyzer.ProjectFile, targetFramework: targetFramework)
            && FrameworkMsBuildLocator.FindPath() is { } msBuildPath)
        {
            options.EnvironmentVariables[key: EnvironmentVariables.MSBUILD_EXE_PATH] = msBuildPath;
        }

        return analyzer.EnvironmentFactory.GetBuildEnvironment(targetFramework: targetFramework, options: options)!;
    }

    private static bool IsNetFramework(string targetFramework) =>
        targetFramework.StartsWith(value: "net", comparisonType: StringComparison.OrdinalIgnoreCase)
        && targetFramework[3..].All(predicate: char.IsAsciiDigit);

    private static Dictionary<string, string> Merge(
        IEnumerable<KeyValuePair<string, string>> first,
        IEnumerable<KeyValuePair<string, string>> second)
    {
        var merged = new Dictionary<string, string>(collection: first, comparer: StringComparer.OrdinalIgnoreCase);
        foreach (var item in second)
        {
            merged[key: item.Key] = item.Value;
        }

        return merged;
    }

    private static string? FindGlobalJson(string projectPath)
    {
        for (var directory = Path.GetDirectoryName(path: projectPath); !string.IsNullOrEmpty(value: directory); directory = Path.GetDirectoryName(path: directory))
        {
            var path = Path.Combine(path1: directory, path2: "global.json");
            if (File.Exists(path: path))
            {
                return path;
            }
        }

        return null;
    }

    private sealed record EnvironmentKey(
        bool RequiresNetFramework,
        bool UsesSdk,
        string TargetFrameworks,
        string? GlobalJsonPath);
}
