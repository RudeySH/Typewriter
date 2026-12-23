namespace Typewriter.Buildalyzer;

internal static class RestoreState
{
    private const string StampFileName = "typewriter.restore.stamp";
    private static readonly string[] SharedInputs =
    [
        "Directory.Build.props",
        "Directory.Build.targets",
        "Directory.Packages.props",
        "global.json",
        "nuget.config",
    ];

    public static bool IsCurrent(IReadOnlyList<ProjectBatchItem> projects)
    {
        var directories = new HashSet<string>(comparer: StringComparer.OrdinalIgnoreCase);
        var inputs = projects.Select(selector: project => project.Analyzer.ProjectFile.Path).ToList();
        foreach (var path in projects.Select(selector: project => project.Analyzer.ProjectFile.Path))
        {
            for (var directory = Path.GetDirectoryName(path: path); !string.IsNullOrEmpty(value: directory) && directories.Add(item: directory); directory = Path.GetDirectoryName(path: directory))
            {
                inputs.AddRange(collection: SharedInputs.Select(selector: name => Path.Combine(path1: directory, path2: name)));
            }
        }

        return IsNewer(outputs: projects.Select(selector: project => GetDefaultAssetsPath(projectPath: project.Analyzer.ProjectFile.Path)), inputs: inputs);
    }

    // MSBuildAllProjects names the last changed import, so this also covers imports that only MSBuild can find.
    public static bool IsCurrent(IReadOnlyCollection<BuiltProject> projects) =>
        IsNewer(
            outputs: projects.Select(selector: project => project.GetProperty(name: "ProjectAssetsFile") ?? GetDefaultAssetsPath(projectPath: project.ProjectFilePath)),
            inputs: projects.SelectMany(selector: project => (project.GetProperty(name: "MSBuildAllProjects") ?? string.Empty).Split(separator: ';', options: StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));

    // A restore that has nothing to do leaves its files alone, so their age alone cannot tell that it ran.
    public static void MarkRestored(IReadOnlyCollection<BuiltProject> projects, DateTime restoredAt)
    {
        foreach (var project in projects)
        {
            var assetsPath = project.GetProperty(name: "ProjectAssetsFile") ?? GetDefaultAssetsPath(projectPath: project.ProjectFilePath);
            if (!File.Exists(path: assetsPath))
            {
                continue;
            }

            try
            {
                var stampPath = GetStampPath(assetsPath: assetsPath);
#pragma warning disable SCS0018,SEC0116 // The stamp is written beside the assets file that MSBuild reported.
                File.WriteAllBytes(path: stampPath, bytes: []);
#pragma warning restore SCS0018,SEC0116
                File.SetLastWriteTimeUtc(path: stampPath, lastWriteTimeUtc: restoredAt);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Without a stamp the next request restores again.
                return;
            }
        }
    }

    private static bool IsNewer(IEnumerable<string> outputs, IEnumerable<string> inputs)
    {
        var restoredAt = DateTime.MaxValue;
        foreach (var assetsPath in outputs)
        {
            if (!File.Exists(path: assetsPath))
            {
                return false;
            }

            // A missing stamp has a write time in 1601.
            var assetsRestoredAt = File.GetLastWriteTimeUtc(path: assetsPath);
            var stampedAt = File.GetLastWriteTimeUtc(path: GetStampPath(assetsPath: assetsPath));
            var latest = stampedAt > assetsRestoredAt ? stampedAt : assetsRestoredAt;
            restoredAt = latest < restoredAt ? latest : restoredAt;
        }

        return inputs
            .Distinct(comparer: StringComparer.OrdinalIgnoreCase)
            .Where(predicate: path => !IsRestoreOutput(path: path))
            .All(predicate: path => File.GetLastWriteTimeUtc(path: path) <= restoredAt);
    }

    private static bool IsRestoreOutput(string path) =>
        path.EndsWith(value: ".nuget.g.props", comparisonType: StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(value: ".nuget.g.targets", comparisonType: StringComparison.OrdinalIgnoreCase);

    private static string GetDefaultAssetsPath(string projectPath) =>
        Path.Combine(path1: Path.GetDirectoryName(path: projectPath)!, path2: "obj", path3: "project.assets.json");

    private static string GetStampPath(string assetsPath) =>
        Path.Combine(path1: Path.GetDirectoryName(path: assetsPath)!, path2: StampFileName);
}
