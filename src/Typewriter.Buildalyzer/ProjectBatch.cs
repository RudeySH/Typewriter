using System.Xml;
using System.Xml.Linq;
using Buildalyzer;
using Buildalyzer.Environment;
using Microsoft.Build.Framework;

namespace Typewriter.Buildalyzer;

internal static class ProjectBatch
{
    private const string ItemName = "TypewriterProject";

    public static ProjectBatchKey CreateKey(
        string projectPath,
        string? targetFramework,
        IReadOnlyList<string> declaredTargetFrameworks)
    {
        // Requesting the only declared target framework builds the same project as requesting none.
        var isDefault = string.IsNullOrWhiteSpace(value: targetFramework)
            || (declaredTargetFrameworks.Count == 1 && string.Equals(a: declaredTargetFrameworks[index: 0], b: targetFramework, comparisonType: StringComparison.OrdinalIgnoreCase));
        return new ProjectBatchKey(
            ProjectPath: projectPath.ToUpperInvariant(),
            TargetFramework: isDefault ? string.Empty : targetFramework!.ToUpperInvariant());
    }

    public static IReadOnlyList<ProjectBatchItem> FindProjects(
        AnalyzerManager manager,
        IEnumerable<(string ProjectPath, string? TargetFramework)> roots,
        out bool foundAll)
    {
        foundAll = true;
        var projects = new Dictionary<ProjectBatchKey, ProjectBatchItem>();
        var references = new Dictionary<string, IReadOnlyList<string>>(comparer: StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string ProjectPath, string? TargetFramework)>(collection: roots);
        while (queue.TryDequeue(result: out var next))
        {
            // Other project types do not run the C# compiler.
            if (!next.ProjectPath.EndsWith(value: ".csproj", comparisonType: StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path: next.ProjectPath)
                || manager.GetProject(projectFilePath: next.ProjectPath) is not { } analyzer)
            {
                foundAll = false;
                continue;
            }

            var declared = analyzer.ProjectFile.TargetFrameworks;
            var requested = declared.Contains(value: next.TargetFramework, comparer: StringComparer.OrdinalIgnoreCase) ? next.TargetFramework : null;
            var targetFramework = requested ?? (declared.Length == 1 ? declared[0] : null);
            var key = CreateKey(projectPath: next.ProjectPath, targetFramework: requested, declaredTargetFrameworks: declared);

            // Only MSBuild can tell which target framework any other project uses.
            if (targetFramework is null)
            {
                foundAll = false;
                continue;
            }

            if (!projects.TryAdd(key: key, value: new ProjectBatchItem(Key: key, Analyzer: analyzer, TargetFramework: targetFramework, IsDefault: key.TargetFramework.Length == 0)))
            {
                continue;
            }

            if (!references.TryGetValue(key: next.ProjectPath, value: out var projectReferences))
            {
                projectReferences = ReadProjectReferences(projectPath: next.ProjectPath);
                references.Add(key: next.ProjectPath, value: projectReferences);
            }

            foreach (var reference in projectReferences)
            {
                queue.Enqueue(item: (reference, next.TargetFramework ?? targetFramework));
            }
        }

        return projects.Values.ToArray();
    }

    public static IReadOnlyDictionary<ProjectBatchKey, BuiltProject> Build(
        IReadOnlyList<ProjectBatchItem> projects,
        BuildEnvironment environment,
        IReadOnlyDictionary<string, string> solutionProperties)
    {
        var path = Path.Combine(path1: Path.GetTempPath(), path2: $"Typewriter.{Guid.NewGuid():N}.proj");
        try
        {
            CreateProject(projects: projects).Save(fileName: path);
            var analyzer = new AnalyzerManager().GetProject(projectFilePath: path);
            foreach (var property in solutionProperties)
            {
                analyzer.SetGlobalProperty(key: property.Key, value: property.Value);
            }

            var results = analyzer.Build(buildEnvironment: environment);
            return ReadProjects(projects: projects, events: results.BuildEventArguments);
        }
        finally
        {
#pragma warning disable SCS0018,SEC0116 // The path is a temporary file created above.
            File.Delete(path: path);
#pragma warning restore SCS0018,SEC0116
        }
    }

    private static XDocument CreateProject(IReadOnlyList<ProjectBatchItem> projects) =>
        new(
            content: new XElement(
                name: "Project",
                new XElement(
                    name: "ItemGroup",
                    content: projects.Select(
                        selector: project => new XElement(
                            name: ItemName,
                            new XAttribute(name: "Include", value: Escape(value: project.Analyzer.ProjectFile.Path)),
                            project.IsDefault ? null : new XElement(name: "AdditionalProperties", content: "TargetFramework=" + project.TargetFramework)))),
                new XElement(
                    name: "Target",
                    new XAttribute(name: "Name", value: "Compile"),
                    new XElement(
                        name: "MSBuild",
                        new XAttribute(name: "Projects", value: $"@({ItemName})"),
                        new XAttribute(name: "Targets", value: "Compile"),
                        new XAttribute(name: "ContinueOnError", value: "true")))));

    private static Dictionary<ProjectBatchKey, BuiltProject> ReadProjects(
        IReadOnlyList<ProjectBatchItem> projects,
        IReadOnlyList<BuildEventArgs> events)
    {
        var succeeded = events.OfType<ProjectFinishedEventArgs>()
            .Where(predicate: finished => finished.Succeeded)
            .Select(selector: finished => GetContext(args: finished))
            .ToHashSet();
        var coreCompileTargets = events.OfType<TargetStartedEventArgs>()
            .Where(predicate: target => string.Equals(a: target.TargetName, b: "CoreCompile", comparisonType: StringComparison.Ordinal))
            .Select(selector: target => (GetContext(args: target), target.BuildEventContext?.TargetId))
            .ToHashSet();
        var commandLines = events.OfType<TaskCommandLineEventArgs>()
            .Where(predicate: command => coreCompileTargets.Contains(item: (GetContext(args: command), command.BuildEventContext?.TargetId)))
            .ToLookup(keySelector: command => GetContext(args: command), elementSelector: command => command.CommandLine);
        var items = projects.ToDictionary(keySelector: project => project.Key);
        var built = new Dictionary<ProjectBatchKey, BuiltProject>();
        foreach (var started in events.OfType<ProjectStartedEventArgs>())
        {
            var context = GetContext(args: started);
            if (started.ProjectFile is null || !succeeded.Contains(item: context) || commandLines[key: context].Count() != 1)
            {
                continue;
            }

            var requested = started.GlobalProperties?.TryGetValue(key: "TargetFramework", value: out var value) == true ? value : null;
            var key = new ProjectBatchKey(
                ProjectPath: Path.GetFullPath(path: started.ProjectFile).ToUpperInvariant(),
                TargetFramework: requested?.ToUpperInvariant() ?? string.Empty);
            if (items.TryGetValue(key: key, value: out var item)
                && BuiltProject.Create(started: started, commandLine: commandLines[key: context].Single(), targetFramework: item.TargetFramework) is { SourceFiles.Count: > 0 } project)
            {
                built[key: key] = project;
            }
        }

        return built;
    }

    private static (int NodeId, int ProjectContextId) GetContext(BuildEventArgs args) =>
        (args.BuildEventContext?.NodeId ?? 0, args.BuildEventContext?.ProjectContextId ?? 0);

    private static IReadOnlyList<string> ReadProjectReferences(string projectPath)
    {
        try
        {
            var projectDirectory = Path.GetDirectoryName(path: projectPath)!;
            return XDocument.Load(uri: projectPath)
                .Descendants()
                .Where(predicate: element => string.Equals(a: element.Name.LocalName, b: "ProjectReference", comparisonType: StringComparison.Ordinal))
                .Select(selector: element => element.Attribute(name: "Include")?.Value)
                .Where(predicate: include => !string.IsNullOrWhiteSpace(value: include) && include.IndexOfAny(anyOf: ['$', '*', ';', '@']) < 0)
                .Select(selector: include => Path.GetFullPath(path: Path.Combine(path1: projectDirectory, path2: include!.Replace(oldChar: '\\', newChar: Path.DirectorySeparatorChar))))
                .ToArray();
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Escape(string value) =>
        string.Concat(values: value.Select(selector: character => "%$@'();?*".Contains(value: character) ? $"%{(int)character:X2}" : character.ToString()));
}
