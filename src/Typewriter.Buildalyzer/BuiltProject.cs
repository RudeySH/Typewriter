using System.Collections;
using System.Globalization;
using Buildalyzer;
using Microsoft.Build.Framework;

namespace Typewriter.Buildalyzer;

internal sealed record BuiltProject(
    string ProjectFilePath,
    bool Succeeded,
    string? TargetFramework,
    IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<BuiltProjectUsing>? Usings,
    IReadOnlyList<string> ProjectReferences,
    CompilerCommand? CompilerCommand)
{
    public IReadOnlyList<string> SourceFiles { get; } = CompilerCommand?.SourceFiles.Select(selector: file => file.ToString(format: null, formatProvider: CultureInfo.InvariantCulture)).ToArray() ?? [];

    public static BuiltProject Create(IAnalyzerResult result)
    {
        var usings = result.Items.GetValueOrDefault(key: "Using")?
            .Select(selector: item => new BuiltProjectUsing(Name: item.ItemSpec, Alias: item.Metadata.GetValueOrDefault(key: "Alias"), Static: item.Metadata.GetValueOrDefault(key: "Static")))
            .ToArray();
        return new BuiltProject(
            ProjectFilePath: result.ProjectFilePath,
            Succeeded: result.Succeeded,
            TargetFramework: result.TargetFramework,
            Properties: result.Properties,
            Usings: usings,
            ProjectReferences: result.ProjectReferences.ToArray(),
            CompilerCommand: (result as AnalyzerResult)?.CompilerCommand);
    }

    public static BuiltProject? Create(
        ProjectStartedEventArgs started,
        string commandLine,
        string? targetFramework)
    {
        if (started.ProjectFile is not { } projectPath || started.Properties is null || started.Items is null)
        {
            return null;
        }

        var projectDirectory = Path.GetDirectoryName(path: projectPath)!;
        var properties = started.Properties
            .Cast<DictionaryEntry>()
            .ToDictionary(
                keySelector: entry => entry.Key.ToString()!,
                elementSelector: entry => entry.Value?.ToString() ?? string.Empty,
                comparer: StringComparer.OrdinalIgnoreCase);
        if (properties.Count == 0)
        {
            return null;
        }

        var items = started.Items
            .Cast<DictionaryEntry>()
            .Where(predicate: entry => entry.Value is ITaskItem)
            .ToLookup(
                keySelector: entry => entry.Key.ToString()!,
                elementSelector: entry => (ITaskItem)entry.Value!,
                comparer: StringComparer.OrdinalIgnoreCase);
        targetFramework = properties.GetValueOrDefault(key: nameof(TargetFramework)) ?? targetFramework;
        if (targetFramework is null)
        {
            return null;
        }

        var usings = items[key: "Using"]
            .Select(selector: item => new BuiltProjectUsing(Name: item.ItemSpec, Alias: item.GetMetadata(metadataName: "Alias"), Static: item.GetMetadata(metadataName: "Static")))
            .ToArray();
        var projectReferences = items[key: "ProjectReference"]
            .Select(selector: item => Path.GetFullPath(path: Path.Combine(path1: projectDirectory, path2: item.ItemSpec)))
            .Distinct(comparer: StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var compilerCommand = Compiler.CommandLine.Parse(baseDir: new DirectoryInfo(path: projectDirectory), commandLine: commandLine, language: CompilerLanguage.CSharp);
        return new BuiltProject(
            ProjectFilePath: projectPath,
            Succeeded: true,
            TargetFramework: targetFramework,
            Properties: properties,
            Usings: usings.Length > 0 ? usings : null,
            ProjectReferences: projectReferences,
            CompilerCommand: compilerCommand);
    }

    public string? GetProperty(string name) => Properties.GetValueOrDefault(key: name);
}
