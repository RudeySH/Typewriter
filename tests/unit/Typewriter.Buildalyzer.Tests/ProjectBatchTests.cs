using AwesomeAssertions;
using Typewriter.Abstractions;
using Xunit;

namespace Typewriter.Buildalyzer.Tests;

public sealed class ProjectBatchTests : IDisposable
{
    private readonly string _directory = Path.Combine(path1: Path.GetTempPath(), path2: "Typewriter.Batch (100%)-" + Guid.NewGuid().ToString(format: "N"));

    public ProjectBatchTests()
    {
        Directory.CreateDirectory(path: _directory);
    }

    public void Dispose() => Directory.Delete(path: _directory, recursive: true);

    [Fact]
    public async Task ProjectsBuiltTogetherMatchProjectsBuiltAlone()
    {
        await AddProjectAsync(name: "Shared", properties: "<TargetFramework>netstandard2.0</TargetFramework>");
        await AddProjectAsync(name: "Multi", properties: "<TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks><Nullable>enable</Nullable>", references: ["Shared"]);
        await AddProjectAsync(
            name: "App",
            properties: "<TargetFramework>net10.0</TargetFramework><AssemblyName>Custom.App</AssemblyName><ImplicitUsings>enable</ImplicitUsings><DefineConstants>$(DefineConstants);BATCH</DefineConstants>",
            references: ["Shared", "Multi"]);
        IProjectWorkspaceLoader loader = new MsBuildProjectLoader();
        var session = (MsBuildProjectLoader.LoadSession)loader.CreateSession();

        foreach (var (name, targetFrameworks) in new[] { ("App", new[] { "net10.0" }), ("Shared", ["netstandard2.0"]), ("Multi", ["netstandard2.0", "net10.0"]) })
        {
            var project = new ProjectContext(ProjectPath: GetProjectPath(name: name), WorkspacePath: _directory, TargetFramework: string.Equals(a: name, b: "App", comparisonType: StringComparison.Ordinal) ? null : "net10.0");
            var together = await session.LoadAsync(project: project, cancellationToken: CancellationToken.None);
            var alone = await loader.LoadAsync(project: project, cancellationToken: CancellationToken.None);

            session.TryGetBuiltProject(projectPath: project.ProjectPath, targetFramework: targetFrameworks.Length > 1 ? "net10.0" : null, declaredTargetFrameworks: targetFrameworks).Should().NotBeNull();
            together.Diagnostics.Should().BeEmpty();
            together.SourceFiles.Should().NotBeEmpty();
            together.ReferencePaths.Should().NotBeEmpty();
            together.Should().BeEquivalentTo(expectation: alone, config: options => options.WithStrictOrdering());
        }
    }

    [Fact]
    public async Task RestoreRunsOnlyWhenAnInputChanged()
    {
        await LogRestoresAsync();
        var importPath = Path.Combine(path1: _directory, path2: "Custom.import");
        await File.WriteAllTextAsync(path: importPath, contents: "<Project />");
        await AddProjectAsync(name: "Shared", properties: "<TargetFramework>net10.0</TargetFramework>", import: importPath);
        await AddProjectAsync(name: "App", properties: "<TargetFramework>net10.0</TargetFramework>", references: ["Shared"]);

        (await LoadAndCountRestoresAsync()).Should().Be(1);
        (await LoadAndCountRestoresAsync()).Should().Be(1);

        File.SetLastWriteTimeUtc(path: importPath, lastWriteTimeUtc: DateTime.UtcNow);
        (await LoadAndCountRestoresAsync()).Should().Be(2);
        (await LoadAndCountRestoresAsync()).Should().Be(2);

        File.SetLastWriteTimeUtc(path: GetProjectPath(name: "Shared"), lastWriteTimeUtc: DateTime.UtcNow);
        (await LoadAndCountRestoresAsync()).Should().Be(3);

        Directory.Delete(path: Path.Combine(path1: _directory, path2: "Shared", path3: "obj"), recursive: true);
        (await LoadAndCountRestoresAsync()).Should().Be(4);
    }

    [Fact]
    public async Task RestoreRunsForProjectsThatAreNotBuiltTogether()
    {
        await LogRestoresAsync();
        await File.WriteAllTextAsync(
            path: Path.Combine(path1: _directory, path2: "Custom.import"),
            contents: "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await AddProjectAsync(name: "Shared", properties: string.Empty, import: "Custom.import");
        await AddProjectAsync(name: "Other", properties: "<TargetFramework>net10.0</TargetFramework>");
        await AddProjectAsync(name: "App", properties: "<TargetFramework>net10.0</TargetFramework>", references: ["Other", "Shared"]);

        (await LoadAndCountRestoresAsync()).Should().Be(1);
        (await LoadAndCountRestoresAsync()).Should().Be(2);
    }

    [Fact]
    public async Task ReferencesLoadedByAnEarlierSessionAreNotBuiltAgain()
    {
        await AddProjectAsync(name: "Shared", properties: "<TargetFramework>net10.0</TargetFramework>");
        await AddProjectAsync(name: "App", properties: "<TargetFramework>net10.0</TargetFramework>", references: ["Shared"]);
        IProjectWorkspaceLoader loader = new MsBuildProjectLoader();
        var first = (MsBuildProjectLoader.LoadSession)loader.CreateSession();
        var second = (MsBuildProjectLoader.LoadSession)loader.CreateSession();

        await LoadAsync(session: first, name: "App");
        await LoadAsync(session: first, name: "Shared");
        var third = (MsBuildProjectLoader.LoadSession)loader.CreateSession();
        await LoadAsync(session: second, name: "App");
        await LoadAsync(session: third, name: "App");

        IsBuilt(session: first).Should().BeTrue();
        IsBuilt(session: second).Should().BeTrue();
        IsBuilt(session: third).Should().BeFalse();

        bool IsBuilt(MsBuildProjectLoader.LoadSession session) =>
            session.TryGetBuiltProject(projectPath: GetProjectPath(name: "Shared"), targetFramework: null, declaredTargetFrameworks: ["net10.0"]) is not null;
    }

    private async Task LoadAsync(IProjectWorkspaceLoader session, string name)
    {
        var result = await session.LoadAsync(
            project: new ProjectContext(ProjectPath: GetProjectPath(name: name), WorkspacePath: _directory),
            cancellationToken: CancellationToken.None);
        result.Diagnostics.Should().BeEmpty();
    }

    private Task LogRestoresAsync() =>
        File.WriteAllTextAsync(
            path: Path.Combine(path1: _directory, path2: "Directory.Build.targets"),
            contents: """
                      <Project>
                        <Target Name="LogRestore" BeforeTargets="Restore">
                          <WriteLinesToFile File="$(MSBuildThisFileDirectory)restore.log" Lines="restore" />
                        </Target>
                      </Project>
                      """);

    private async Task<int> LoadAndCountRestoresAsync()
    {
        IProjectWorkspaceLoader loader = new MsBuildProjectLoader();
        var result = await loader.CreateSession().LoadAsync(
            project: new ProjectContext(ProjectPath: GetProjectPath(name: "App"), WorkspacePath: _directory),
            cancellationToken: CancellationToken.None);
        result.Diagnostics.Should().BeEmpty();
        return (await File.ReadAllLinesAsync(path: Path.Combine(path1: _directory, path2: "restore.log"))).Length;
    }

    private async Task AddProjectAsync(string name, string properties, string[]? references = null, string? import = null)
    {
        Directory.CreateDirectory(path: Path.Combine(path1: _directory, path2: name));
        var items = string.Concat(values: (references ?? []).Select(selector: reference => $"<ProjectReference Include=\"..\\{reference}\\{reference}.csproj\" />"));
        var importElement = import is null ? string.Empty : "<Import Project=\"../Custom.import\" />";
        await File.WriteAllTextAsync(
            path: GetProjectPath(name: name),
            contents: $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{properties}</PropertyGroup><ItemGroup>{items}</ItemGroup>{importElement}</Project>");
        await File.WriteAllTextAsync(path: Path.Combine(path1: _directory, path2: name, path3: name + ".cs"), contents: $"public class {name} {{ }}");
    }

    private string GetProjectPath(string name) => Path.Combine(path1: _directory, path2: name, path3: name + ".csproj");
}
