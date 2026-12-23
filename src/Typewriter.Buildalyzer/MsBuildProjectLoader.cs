using Microsoft.Build.Framework;
using Typewriter.Abstractions;

namespace Typewriter.Buildalyzer;

public sealed class MsBuildProjectLoader : IProjectWorkspaceLoader
{
    private const string CreateSatelliteAssembliesDependsOnPropertyName = "CreateSatelliteAssembliesDependsOn";
    private const string PrepareForRunDependsOnPropertyName = "PrepareForRunDependsOn";
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _loadedProjects = new(comparer: PathComparer);

    IProjectWorkspaceLoader IProjectWorkspaceLoader.CreateSession() => new LoadSession(loadedProjects: _loadedProjects);

    public Task<ProjectLoadResult> LoadAsync(
        ProjectContext project,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument: project);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(result: LoadCore(project: project, restore: true, cancellationToken: cancellationToken));
    }

    internal static bool IsInAnyDirectory(
        string path,
        HashSet<string> directories)
    {
        if (directories.Count == 0)
        {
            return false;
        }

        // Probe ancestors instead of scanning every referenced directory per file.
        var directory = path;
        while (!string.IsNullOrEmpty(value: directory))
        {
            if (directories.TryGetValue(equalValue: directory, actualValue: out var root)
                && IsSameOrChildPath(path: path, root: root))
            {
                return true;
            }

            directory = Path.GetDirectoryName(path: directory);
        }

        return false;
    }

    private static ProjectLoadResult LoadCore(
        ProjectContext project,
        bool restore,
        CancellationToken cancellationToken,
        LoadSession? session = null)
    {
        var projectPath = Path.GetFullPath(path: project.ProjectPath);
        if (!File.Exists(path: projectPath))
        {
            return CreateErrorResult(
                projectPath: projectPath,
                message: $"Project file does not exist: {projectPath}.");
        }

        var state = new LoadState(projectPath: projectPath, restore: restore, session: session);
        try
        {
            var workspacePath = Path.GetFullPath(path: project.WorkspacePath);
            var manager = session?.GetManager(workspacePath: workspacePath) ?? CreateAnalyzerManager(workspacePath: workspacePath);
            var solutionProperties = CreateSolutionProperties(workspacePath: workspacePath);
            LoadProject(
                manager: manager,
                projectPath: projectPath,
                requestedTargetFramework: project.TargetFramework,
                isRootProject: true,
                state: state,
                solutionProperties: solutionProperties,
                cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            state.Diagnostics.Add(
                item: new GenerationDiagnostic(
                    File: projectPath,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Error,
                    Message: $"Buildalyzer failed to load project metadata: {exception.Message}",
                    Code: "TW0003"));
        }

        return state.ToResult();
    }

#pragma warning disable MA0051 // Method is too long
    private static void LoadProject(
        global::Buildalyzer.AnalyzerManager manager,
        string projectPath,
        string? requestedTargetFramework,
        bool isRootProject,
        LoadState state,
        IReadOnlyDictionary<string, string> solutionProperties,
        CancellationToken cancellationToken)
#pragma warning restore MA0051 // Method is too long
    {
        cancellationToken.ThrowIfCancellationRequested();
        projectPath = Path.GetFullPath(path: projectPath);
        if (!state.VisitedProjects.Add(item: projectPath))
        {
            return;
        }

        if (!File.Exists(path: projectPath))
        {
            state.Diagnostics.Add(
                item: new GenerationDiagnostic(
                    File: projectPath,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Error,
                    Message: $"Project file does not exist: {projectPath}.",
                    Code: "TW0003"));
            return;
        }

        var analyzer = manager.GetProject(projectFilePath: projectPath);
        if (analyzer is null)
        {
            state.Diagnostics.Add(
                item: new GenerationDiagnostic(
                    File: projectPath,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Error,
                    Message: $"Buildalyzer could not create a project analyzer for: {projectPath}.",
                    Code: "TW0003"));
            return;
        }

        var declaredTargetFrameworks = analyzer.ProjectFile.TargetFrameworks;
        if (!string.IsNullOrWhiteSpace(value: requestedTargetFramework)
            && declaredTargetFrameworks.Length > 0
            && !declaredTargetFrameworks.Contains(value: requestedTargetFramework, comparer: StringComparer.OrdinalIgnoreCase))
        {
            requestedTargetFramework = null;
        }

        if (state.Session?.TryGetBuiltProject(
                projectPath: projectPath,
                targetFramework: requestedTargetFramework,
                declaredTargetFrameworks: declaredTargetFrameworks) is { } builtProject)
        {
            AddProject(state: state, result: builtProject, isRootProject: isRootProject);
            return;
        }

        ApplyGlobalProperties(analyzer: analyzer, properties: solutionProperties);

        var isInnerBuild = !string.IsNullOrWhiteSpace(value: requestedTargetFramework) || !analyzer.ProjectFile.IsMultiTargeted;
        var results = BuildProject(state: state, analyzer: analyzer, requestedTargetFramework: requestedTargetFramework, isInnerBuild: isInnerBuild);

        // ProjectFile does not read TargetFrameworks set in an import, so only MSBuild can tell the project is multi-targeted.
        if (isInnerBuild && analyzer.ProjectFile.TargetFrameworks.Length == 0 && IsMissingCompileTarget(results: results))
        {
            results = BuildProject(state: state, analyzer: analyzer, requestedTargetFramework: requestedTargetFramework, isInnerBuild: false);
        }

        var result = SelectResult(results: results, requestedTargetFramework: requestedTargetFramework);
        if (result is null)
        {
            state.Diagnostics.AddRange(
                collection: CreateBuildErrorDiagnostics(
                    results: results,
                    projectPath: projectPath,
                    fallbackMessage: $"Buildalyzer did not return metadata for project: {projectPath}."));
            return;
        }

        if (result.SourceFiles.Length == 0)
        {
            var capturedDiagnostics = GetCapturedBuildErrorDiagnostics(results: results, projectPath: projectPath);

            // Buildalyzer can report an overall "succeeded" result (for example when an unconditional
            // <Import> in an old-style, non-SDK project cannot be resolved) while still logging a real
            // MSBuild error and returning zero source files. Surface the captured error in that case
            // instead of silently treating the project as empty. See: https://github.com/AdaskoTheBeAsT/Typewriter/issues/69
            if (!result.Succeeded || capturedDiagnostics.Count > 0)
            {
                if (capturedDiagnostics.Count > 0)
                {
                    state.Diagnostics.AddRange(collection: capturedDiagnostics);
                }
                else
                {
                    state.Diagnostics.Add(
                        item: new GenerationDiagnostic(
                            File: projectPath,
                            Line: null,
                            Column: null,
                            Severity: DiagnosticSeverity.Error,
                            Message: $"Buildalyzer could not evaluate project: {projectPath}.",
                            Code: "TW0003"));
                }

                return;
            }
        }

        AddProject(state: state, result: BuiltProject.Create(result: result), isRootProject: isRootProject);
    }

    private static void AddProject(
        LoadState state,
        BuiltProject result,
        bool isRootProject)
    {
        if (isRootProject)
        {
            state.ProjectDirectory = Path.GetDirectoryName(path: result.ProjectFilePath) ?? Environment.CurrentDirectory;
            state.TargetFramework = result.TargetFramework;
            state.AssemblyName = result.GetProperty(name: "AssemblyName");
            state.NullableEnabled = IsEnabled(value: result.GetProperty(name: "Nullable"));
            state.ImplicitUsingsEnabled = IsEnabled(value: result.GetProperty(name: "ImplicitUsings"));
            state.GlobalUsings.UnionWith(other: GetImplicitUsings(enabled: state.ImplicitUsingsEnabled, result: result));
            state.PreprocessorSymbols.UnionWith(other: result.CompilerCommand?.PreprocessorSymbolNames ?? []);
        }

        var currentProjectDirectory = Path.GetDirectoryName(path: result.ProjectFilePath) ?? Environment.CurrentDirectory;
        currentProjectDirectory = Path.GetFullPath(path: currentProjectDirectory);
        var projectReferences = result.ProjectReferences
            .Select(selector: Path.GetFullPath)
            .Where(predicate: File.Exists)
            .ToArray();
        var projectReferenceDirectories = projectReferences
            .Select(selector: Path.GetDirectoryName)
            .Where(predicate: directory => !string.IsNullOrWhiteSpace(value: directory))
            .Select(selector: directory => Path.GetFullPath(path: directory!))
            .Where(predicate: directory => !PathEquals(left: directory, right: currentProjectDirectory))
            .ToHashSet(comparer: PathComparer);

        state.SourceFiles.UnionWith(
            other: result.SourceFiles
                .Where(predicate: File.Exists)
                .Where(predicate: IsMetadataSourceFile)
                .Select(selector: Path.GetFullPath)
                .Where(predicate: path => !IsInAnyDirectory(path: path, directories: projectReferenceDirectories)));
        state.ReferencePaths.UnionWith(
            other: (result.CompilerCommand?.MetadataReferences ?? [])
                .Where(predicate: File.Exists)
                .Select(selector: Path.GetFullPath));
        state.AnalyzerReferences.UnionWith(
            other: (result.CompilerCommand?.AnalyzerReferences ?? [])
                .Select(selector: path => path.ToString(format: null, formatProvider: System.Globalization.CultureInfo.InvariantCulture))
                .Select(selector: path => ResolveProjectRelativePath(projectPath: result.ProjectFilePath, path: path))
                .Where(predicate: File.Exists)
                .Select(selector: Path.GetFullPath));
        state.AdditionalFiles.UnionWith(
            other: (result.CompilerCommand?.AdditionalFiles ?? [])
                .Select(selector: path => path.ToString(format: null, formatProvider: System.Globalization.CultureInfo.InvariantCulture))
                .Select(selector: path => ResolveProjectRelativePath(projectPath: result.ProjectFilePath, path: path))
                .Where(predicate: File.Exists)
                .Select(selector: Path.GetFullPath));
        state.AnalyzerConfigFiles.UnionWith(
            other: (result.CompilerCommand?.AnalyzerConfigPaths ?? [])
                .Select(selector: path => path.ToString(format: null, formatProvider: System.Globalization.CultureInfo.InvariantCulture))
                .Select(selector: path => ResolveProjectRelativePath(projectPath: result.ProjectFilePath, path: path))
                .Where(predicate: File.Exists)
                .Select(selector: Path.GetFullPath));

        foreach (var projectReference in projectReferences)
        {
            state.ProjectReferences.Add(item: projectReference);
        }
    }

    private static global::Buildalyzer.IAnalyzerResult? SelectResult(
        global::Buildalyzer.IAnalyzerResults results,
        string? requestedTargetFramework)
    {
        if (!string.IsNullOrWhiteSpace(value: requestedTargetFramework)
            && results.TryGetTargetFramework(targetFramework: requestedTargetFramework, result: out var requestedResult))
        {
            return requestedResult;
        }

        return results.Results.FirstOrDefault(predicate: result => result.Succeeded && result.SourceFiles.Length > 0)
            ?? results.Results.FirstOrDefault();
    }

    private static global::Buildalyzer.IAnalyzerResults BuildProject(
        LoadState state,
        global::Buildalyzer.IProjectAnalyzer analyzer,
        string? requestedTargetFramework,
        bool isInnerBuild)
    {
        var environment = state.Environments.GetEnvironment(
            analyzer: analyzer,
            targetFramework: requestedTargetFramework,
            options: CreateEnvironmentOptions(restore: state.Restore, isInnerBuild: isInnerBuild));
        return string.IsNullOrWhiteSpace(value: requestedTargetFramework)
            ? analyzer.Build(buildEnvironment: environment)
            : analyzer.Build(targetFramework: requestedTargetFramework, buildEnvironment: environment);
    }

    private static bool IsMissingCompileTarget(global::Buildalyzer.IAnalyzerResults results) =>
        results.BuildEventArguments
            .OfType<BuildErrorEventArgs>()
            .Any(predicate: error => string.Equals(a: error.Code, b: "MSB4057", comparisonType: StringComparison.Ordinal));

    private static IReadOnlyList<GenerationDiagnostic> CreateBuildErrorDiagnostics(
        global::Buildalyzer.IAnalyzerResults results,
        string projectPath,
        string fallbackMessage)
    {
        var diagnostics = GetCapturedBuildErrorDiagnostics(results: results, projectPath: projectPath);
        if (diagnostics.Count > 0)
        {
            return diagnostics;
        }

        return
        [
            new GenerationDiagnostic(
                File: projectPath,
                Line: null,
                Column: null,
                Severity: DiagnosticSeverity.Error,
                Message: fallbackMessage,
                Code: "TW0003"),
        ];
    }

    private static IReadOnlyList<GenerationDiagnostic> GetCapturedBuildErrorDiagnostics(
        global::Buildalyzer.IAnalyzerResults results,
        string projectPath) =>
        results.BuildEventArguments
            .OfType<BuildErrorEventArgs>()
            .Select(selector: error => CreateBuildErrorDiagnostic(error: error, projectPath: projectPath))
            .DistinctBy(
                keySelector: diagnostic => new
                {
                    File = diagnostic.File ?? string.Empty,
                    diagnostic.Line,
                    diagnostic.Column,
                    diagnostic.Message,
                    Code = diagnostic.Code ?? string.Empty,
                })
            .ToArray();

    private static GenerationDiagnostic CreateBuildErrorDiagnostic(
        BuildErrorEventArgs error,
        string projectPath) =>
        new(
            File: ResolveBuildErrorFile(errorFile: error.File, projectPath: projectPath),
            Line: error.LineNumber > 0 ? error.LineNumber : null,
            Column: error.ColumnNumber > 0 ? error.ColumnNumber : null,
            Severity: DiagnosticSeverity.Error,
            Message: FormatBuildErrorMessage(error: error),
            Code: "TW0003");

    private static string FormatBuildErrorMessage(BuildErrorEventArgs error)
    {
        var message = string.IsNullOrWhiteSpace(value: error.Message)
            ? "MSBuild reported an error while evaluating project."
            : error.Message;
        if (string.IsNullOrWhiteSpace(value: error.Code)
            || message.Contains(value: error.Code, comparisonType: StringComparison.OrdinalIgnoreCase))
        {
            return message;
        }

        return error.Code + ": " + message;
    }

    private static string ResolveBuildErrorFile(
        string? errorFile,
        string projectPath)
    {
        if (string.IsNullOrWhiteSpace(value: errorFile))
        {
            return projectPath;
        }

        try
        {
            return Path.IsPathRooted(path: errorFile)
                ? Path.GetFullPath(path: errorFile)
                : Path.GetFullPath(
                    path: Path.Combine(
                        path1: Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory,
                        path2: errorFile));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return errorFile;
        }
    }

    private static global::Buildalyzer.AnalyzerManager CreateAnalyzerManager(string workspacePath)
    {
        var solutionPath = ResolveSolutionPath(workspacePath: workspacePath);
        return solutionPath is not null
               && solutionPath.EndsWith(value: ".sln", comparisonType: StringComparison.OrdinalIgnoreCase)
                   ? new global::Buildalyzer.AnalyzerManager(solutionFilePath: solutionPath)
                   : new global::Buildalyzer.AnalyzerManager();
    }

    private static IReadOnlyDictionary<string, string> CreateSolutionProperties(string workspacePath)
    {
        var solutionPath = ResolveSolutionPath(workspacePath: workspacePath);
        if (solutionPath is null)
        {
            return new Dictionary<string, string>(comparer: StringComparer.OrdinalIgnoreCase);
        }

        var solutionDirectory = Path.GetDirectoryName(path: solutionPath) ?? Environment.CurrentDirectory;
        if (!solutionDirectory.EndsWith(value: Path.DirectorySeparatorChar))
        {
            solutionDirectory += Path.DirectorySeparatorChar;
        }

        return new Dictionary<string, string>(comparer: StringComparer.OrdinalIgnoreCase)
        {
            [key: "SolutionDir"] = solutionDirectory,
            [key: "SolutionPath"] = solutionPath,
            [key: "SolutionFileName"] = Path.GetFileName(path: solutionPath),
            [key: "SolutionName"] = Path.GetFileNameWithoutExtension(path: solutionPath),
            [key: "SolutionExt"] = Path.GetExtension(path: solutionPath),
        };
    }

    private static string? ResolveSolutionPath(string workspacePath)
    {
        var fullPath = Path.GetFullPath(path: workspacePath);
        if (IsSolutionFile(path: fullPath) && File.Exists(path: fullPath))
        {
            return fullPath;
        }

        if (!Directory.Exists(path: fullPath))
        {
            return null;
        }

        var solutionFiles = Directory.EnumerateFiles(path: fullPath, searchPattern: "*.sln", searchOption: SearchOption.TopDirectoryOnly)
            .Concat(second: Directory.EnumerateFiles(path: fullPath, searchPattern: "*.slnx", searchOption: SearchOption.TopDirectoryOnly))
            .Order(comparer: StringComparer.OrdinalIgnoreCase)
            .Take(count: 2)
            .ToArray();
        return solutionFiles.Length == 1
            ? solutionFiles[0]
            : null;
    }

    private static void ApplyGlobalProperties(
        global::Buildalyzer.IProjectAnalyzer analyzer,
        IReadOnlyDictionary<string, string> properties)
    {
        foreach (var property in properties)
        {
            analyzer.SetGlobalProperty(key: property.Key, value: property.Value);
        }
    }

    private static bool IsSolutionFile(string path) =>
        path.EndsWith(value: ".sln", comparisonType: StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(value: ".slnx", comparisonType: StringComparison.OrdinalIgnoreCase);

    private static global::Buildalyzer.Environment.EnvironmentOptions CreateEnvironmentOptions(bool restore, bool isInnerBuild)
    {
        var environmentOptions = new global::Buildalyzer.Environment.EnvironmentOptions
        {
            Restore = restore,
        };
        environmentOptions.Arguments.Add(item: "/nodeReuse:false");
        environmentOptions.GlobalProperties[key: CreateSatelliteAssembliesDependsOnPropertyName] = string.Empty;
        environmentOptions.GlobalProperties[key: PrepareForRunDependsOnPropertyName] = string.Empty;
        environmentOptions.GlobalProperties[key: "UseSharedCompilation"] = "false";
        environmentOptions.EnvironmentVariables[key: "MSBUILDDISABLENODEREUSE"] = "1";

        // Clean and IncrementalClean delete build outputs; NonExistentFile still forces CoreCompile.
        environmentOptions.TargetsToBuild.Clear();
        if (isInnerBuild)
        {
            environmentOptions.TargetsToBuild.Add(item: "Compile");
        }
        else
        {
            // The outer build of a multi-targeted project has no Compile target.
            environmentOptions.TargetsToBuild.Add(item: "Build");
            environmentOptions.GlobalProperties[key: "InnerTargets"] = "Compile";
        }

        environmentOptions.GlobalProperties[key: "NonExistentFile"] = Path.Combine(path1: "__NonExistentSubDir__", path2: "__NonExistentFile__");

        return environmentOptions;
    }

    private static ProjectLoadResult CreateErrorResult(
        string projectPath,
        string message) =>
        new(
            ProjectPath: projectPath,
            ProjectDirectory: Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory,
            TargetFramework: null,
            NullableEnabled: false,
            ImplicitUsingsEnabled: false,
            SourceFiles: [],
            PreprocessorSymbols: [],
            GlobalUsings: [],
            ProjectReferences: [],
            ReferencePaths: [],
            AnalyzerReferences: [],
            AdditionalFiles: [],
            AnalyzerConfigFiles: [],
            Diagnostics:
            [
                new GenerationDiagnostic(
                    File: projectPath,
                    Line: null,
                    Column: null,
                    Severity: DiagnosticSeverity.Error,
                    Message: message,
                    Code: "TW0003"),
            ]);

    private static string[] GetImplicitUsings(
        bool enabled,
        BuiltProject result)
    {
        if (!enabled)
        {
            return [];
        }

        if (result.Usings is not null)
        {
            return result.Usings
                .Where(predicate: item => string.IsNullOrWhiteSpace(value: item.Alias) && !IsEnabled(value: item.Static))
                .Select(selector: item => item.Name)
                .ToArray();
        }

#pragma warning disable CC0021 // Use nameof
        return
        [
            "System",
            "System.Collections.Generic",
            "System.IO",
            "System.Linq",
            "System.Net.Http",
            "System.Threading",
            "System.Threading.Tasks",
        ];
#pragma warning restore CC0021 // Use nameof
    }

    private static bool IsEnabled(string? value) =>
        value is not null
        && (value.Equals(value: "enable", comparisonType: StringComparison.OrdinalIgnoreCase)
            || value.Equals(value: "true", comparisonType: StringComparison.OrdinalIgnoreCase));

    private static string ResolveProjectRelativePath(
        string projectPath,
        string path)
    {
        if (Path.IsPathRooted(path: path))
        {
            return path;
        }

        var projectDirectory = Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory;
        return Path.GetFullPath(path: Path.Combine(path1: projectDirectory, path2: path));
    }

    private static bool IsMetadataSourceFile(string path)
    {
        var fullPath = Path.GetFullPath(path: path);
        if (!fullPath.Contains(value: $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", comparisonType: StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var fileName = Path.GetFileName(path: fullPath);
        return !fileName.EndsWith(value: ".AssemblyInfo.cs", comparisonType: StringComparison.OrdinalIgnoreCase)
            && !fileName.EndsWith(value: ".AssemblyAttributes.cs", comparisonType: StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrChildPath(
        string path,
        string root)
    {
        var relativePath = Path.GetRelativePath(relativeTo: root, path: path);
        return string.Equals(a: relativePath, b: ".", comparisonType: StringComparison.Ordinal)
            || (!relativePath.StartsWith(value: "..", comparisonType: StringComparison.Ordinal)
                && !Path.IsPathRooted(path: relativePath));
    }

    private static bool PathEquals(
        string left,
        string right) =>
        string.Equals(
            a: Path.TrimEndingDirectorySeparator(path: Path.GetFullPath(path: left)),
            b: Path.TrimEndingDirectorySeparator(path: Path.GetFullPath(path: right)),
            comparisonType: StringComparison.OrdinalIgnoreCase);

    internal sealed class LoadSession : IProjectWorkspaceLoader
    {
        private static readonly int MaxConcurrentLoads = Math.Clamp(value: Environment.ProcessorCount, min: 1, max: 8);
        private static readonly SemaphoreSlim Concurrency = new(initialCount: MaxConcurrentLoads, maxCount: MaxConcurrentLoads);
        private static readonly SemaphoreSlim RestoreGate = new(initialCount: 1, maxCount: 1);
        private readonly Lock _sync = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _loadedProjects;
        private readonly HashSet<string> _loadedBefore;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _restoreCovered = new(comparer: PathComparer);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> _restoreWaiters = new(comparer: PathComparer);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ProjectBatchKey, BuiltProject> _builtProjects = new();
        private readonly List<(string ProjectPath, string WorkspacePath, string? TargetFramework)> _restorePending = [];
        private string? _workspacePath;
        private global::Buildalyzer.AnalyzerManager? _manager;

        public LoadSession(System.Collections.Concurrent.ConcurrentDictionary<string, byte> loadedProjects)
        {
            _loadedProjects = loadedProjects;
            _loadedBefore = loadedProjects.Keys.ToHashSet(comparer: PathComparer);
        }

        public BuildEnvironmentCache Environments { get; } = new();

        public async Task<ProjectLoadResult> LoadAsync(ProjectContext project, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(argument: project);
            cancellationToken.ThrowIfCancellationRequested();
            var projectPath = Path.GetFullPath(path: project.ProjectPath);

            // Restore already covered the project references of every project loaded before.
            if (_restoreCovered.ContainsKey(key: projectPath))
            {
                return await LoadAsync(project: project, restore: false, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            }

            var workspacePath = Path.GetFullPath(path: project.WorkspacePath);
            lock (_sync)
            {
                _restorePending.Add(item: (projectPath, workspacePath, project.TargetFramework));
            }

            // A project can be ready before the other projects that are loaded with it.
            var ready = _restoreWaiters.GetOrAdd(key: projectPath, valueFactory: static _ => new TaskCompletionSource(creationOptions: TaskCreationOptions.RunContinuationsAsynchronously));
            var pendingLoad = LoadPendingAsync(project: project, projectPath: projectPath, workspacePath: workspacePath, cancellationToken: cancellationToken);
            await Task.WhenAny(task1: pendingLoad, task2: ready.Task).ConfigureAwait(continueOnCapturedContext: false);
            if (!ready.Task.IsCompleted && await pendingLoad.ConfigureAwait(continueOnCapturedContext: false) is { } loadedProject)
            {
                return loadedProject;
            }

            return await LoadAsync(project: project, restore: false, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        }

        public global::Buildalyzer.AnalyzerManager GetManager(string workspacePath)
        {
            lock (_sync)
            {
                if (_manager is null || !PathComparer.Equals(x: _workspacePath, y: workspacePath))
                {
                    // Keep at most one workspace, and never reuse across metadata requests.
                    var manager = CreateAnalyzerManager(workspacePath: workspacePath);
                    _workspacePath = workspacePath;
                    _manager = manager;
                }

                return _manager;
            }
        }

        public BuiltProject? TryGetBuiltProject(
            string projectPath,
            string? targetFramework,
            IReadOnlyList<string> declaredTargetFrameworks) =>
            _builtProjects.GetValueOrDefault(
                key: ProjectBatch.CreateKey(
                    projectPath: projectPath,
                    targetFramework: targetFramework,
                    declaredTargetFrameworks: declaredTargetFrameworks));

        private static Task<T> RunAsync<T>(Func<T> function, CancellationToken cancellationToken) =>
            Task.Factory.StartNew(
                function: function,
                cancellationToken: cancellationToken,
                creationOptions: TaskCreationOptions.LongRunning,
                scheduler: TaskScheduler.Default);

        private async Task<ProjectLoadResult?> LoadPendingAsync(
            ProjectContext project,
            string projectPath,
            string workspacePath,
            CancellationToken cancellationToken)
        {
            // Lets loads requested together register before the first of them restores.
            await Task.CompletedTask.ConfigureAwait(options: ConfigureAwaitOptions.ForceYielding);

            // Concurrent restores write the same obj files of shared project references.
            await RestoreGate.WaitAsync(cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            try
            {
                (string ProjectPath, string? TargetFramework)[] pending;
                lock (_sync)
                {
                    _restorePending.RemoveAll(match: other => _restoreCovered.ContainsKey(key: other.ProjectPath));
                    pending = _restorePending
                        .Where(predicate: other => PathComparer.Equals(x: other.WorkspacePath, y: workspacePath))
                        .Select(selector: other => (other.ProjectPath, other.TargetFramework))
                        .ToArray();
                    _restorePending.RemoveAll(match: other => PathComparer.Equals(x: other.WorkspacePath, y: workspacePath));
                }

                // One restore and one MSBuild process for all waiting projects and their references.
                if (pending.Length > 0)
                {
                    await LoadTogetherAsync(project: project, pending: pending, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                }

                if (!_restoreCovered.ContainsKey(key: projectPath))
                {
                    return await LoadAsync(project: project, restore: true, cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                }

                return null;
            }
            finally
            {
                RestoreGate.Release();
            }
        }

        private async Task<IReadOnlyCollection<KeyValuePair<ProjectBatchKey, BuiltProject>>> BuildAsync(
            IReadOnlyList<(ProjectBatchItem Item, global::Buildalyzer.Environment.BuildEnvironment Environment)> projects,
            IReadOnlyList<string> paths,
            IReadOnlyDictionary<string, string> solutionProperties,
            bool restored,
            CancellationToken cancellationToken)
        {
            var builds = projects
                .GroupBy(keySelector: project => project.Environment.MsBuildExePath, comparer: PathComparer)
                .Select(
                    selector: group => RunAsync(
                        function: () =>
                        {
                            var items = group.Select(selector: project => project.Item).ToArray();
                            var built = ProjectBatch.Build(
                                projects: items,
                                environment: group.First().Environment,
                                solutionProperties: solutionProperties);
                            if (built.Count == items.Length)
                            {
                                AddCompleteGroup(paths: paths, built: built, restored: restored);
                            }

                            return built;
                        },
                        cancellationToken: cancellationToken));
            return (await Task.WhenAll(tasks: builds).ConfigureAwait(continueOnCapturedContext: false))
                .SelectMany(selector: built => built)
                .ToArray();
        }

        private async Task LoadTogetherAsync(
            ProjectContext project,
            IReadOnlyList<(string ProjectPath, string? TargetFramework)> pending,
            CancellationToken cancellationToken)
        {
            try
            {
                var workspacePath = Path.GetFullPath(path: project.WorkspacePath);
                var paths = pending.Select(selector: other => other.ProjectPath).ToArray();
                var projects = FindProjects(workspacePath: workspacePath, pending: pending, foundAll: out var foundAll);
                if (projects.Length < 2 && paths.Length < 2)
                {
                    return;
                }

                var solutionProperties = CreateSolutionProperties(workspacePath: workspacePath);
                var environmentsTask = RunAsync(
                    function: () => projects
                        .AsParallel()
                        .Select(selector: item => (Item: item, Environment: CreateBatchEnvironment(item: item, workspacePath: workspacePath)))
                        .ToArray(),
                    cancellationToken: cancellationToken);
                IReadOnlyCollection<KeyValuePair<ProjectBatchKey, BuiltProject>> built = [];
                if (foundAll && RestoreState.IsCurrent(projects: projects))
                {
                    built = await BuildAsync(
                        projects: await environmentsTask.ConfigureAwait(continueOnCapturedContext: false),
                        paths: paths,
                        solutionProperties: solutionProperties,
                        restored: false,
                        cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                }

                if (built.Count < projects.Length || !IsRestored(paths: paths, built: built.Select(selector: item => item.Value).ToArray()))
                {
                    var restoredAt = DateTime.UtcNow;
                    if (!await RunAsync(function: () => RestoreProjects(project: project, projectPaths: paths), cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false))
                    {
                        return;
                    }

                    built = await BuildAsync(
                        projects: await environmentsTask.ConfigureAwait(continueOnCapturedContext: false),
                        paths: paths,
                        solutionProperties: solutionProperties,
                        restored: true,
                        cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
                    RestoreState.MarkRestored(projects: built.Select(selector: item => item.Value).ToArray(), restoredAt: restoredAt);
                }

                AddBuiltProjects(paths: paths, built: built);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Projects that are not built together still load on their own, which also reports what is wrong.
                _builtProjects.Clear();
            }
        }

        // Projects whose references are all in the same group do not have to wait for the other groups.
        private void AddCompleteGroup(
            IReadOnlyList<string> paths,
            IReadOnlyCollection<KeyValuePair<ProjectBatchKey, BuiltProject>> built,
            bool restored)
        {
            var projects = built.Select(selector: item => item.Value).ToArray();
            var groupPaths = paths
                .Where(predicate: path => projects.Any(predicate: project => PathComparer.Equals(x: project.ProjectFilePath, y: path)))
                .ToArray();
            if (HasAllReferences(paths: groupPaths, built: projects) && (restored || RestoreState.IsCurrent(projects: projects)))
            {
                AddBuiltProjects(paths: groupPaths, built: built);
            }
        }

        private void AddBuiltProjects(
            IReadOnlyList<string> paths,
            IReadOnlyCollection<KeyValuePair<ProjectBatchKey, BuiltProject>> built)
        {
            foreach (var item in built)
            {
                _builtProjects.TryAdd(key: item.Key, value: item.Value);
            }

            foreach (var path in paths)
            {
                _restoreCovered.TryAdd(key: path, value: 0);
                if (_restoreWaiters.TryGetValue(key: path, value: out var waiter))
                {
                    waiter.TrySetResult();
                }
            }
        }

        private ProjectBatchItem[] FindProjects(
            string workspacePath,
            IReadOnlyList<(string ProjectPath, string? TargetFramework)> pending,
            out bool foundAll)
        {
            var projects = ProjectBatch.FindProjects(manager: GetManager(workspacePath: workspacePath), roots: pending, foundAll: out foundAll)
                .Where(predicate: item => !_builtProjects.ContainsKey(key: item.Key))
                .ToArray();
            var requested = projects
                .Where(predicate: item => pending.Any(predicate: other => PathComparer.Equals(x: other.ProjectPath, y: item.Analyzer.ProjectFile.Path)))
                .ToArray();

            // References loaded by an earlier session are usually still cached, so only the requested projects load again.
            if (projects.Except(second: requested).Any(predicate: item => _loadedBefore.Contains(item: item.Analyzer.ProjectFile.Path)))
            {
                foundAll = false;
                return requested;
            }

            return projects;
        }

        // The restore state is only known for projects that were built together.
        private bool IsRestored(IReadOnlyList<string> paths, IReadOnlyList<BuiltProject> built) =>
            HasAllReferences(paths: paths, built: built) && RestoreState.IsCurrent(projects: built);

        private bool HasAllReferences(IReadOnlyList<string> paths, IReadOnlyList<BuiltProject> built)
        {
            var builtPaths = _builtProjects.Values
                .Concat(second: built)
                .Select(selector: project => project.ProjectFilePath)
                .ToHashSet(comparer: PathComparer);
            return paths
                .Concat(second: built.SelectMany(selector: project => project.ProjectReferences))
                .All(predicate: path => builtPaths.Contains(item: path));
        }

        private global::Buildalyzer.Environment.BuildEnvironment CreateBatchEnvironment(ProjectBatchItem item, string workspacePath)
        {
            var options = CreateEnvironmentOptions(restore: false, isInnerBuild: true);
            options.WorkingDirectory = Directory.Exists(path: workspacePath) ? workspacePath : Path.GetDirectoryName(path: workspacePath)!;
            return Environments.GetEnvironment(analyzer: item.Analyzer, targetFramework: item.IsDefault ? null : item.TargetFramework, options: options);
        }

        private async Task<ProjectLoadResult> LoadAsync(ProjectContext project, bool restore, CancellationToken cancellationToken)
        {
            await Concurrency.WaitAsync(cancellationToken: cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            try
            {
                var result = await Task.Factory.StartNew(
                    function: () => LoadCore(project: project, restore: restore, cancellationToken: cancellationToken, session: this),
                    cancellationToken: cancellationToken,
                    creationOptions: TaskCreationOptions.LongRunning,
                    scheduler: TaskScheduler.Default).ConfigureAwait(continueOnCapturedContext: false);
                if (!result.Diagnostics.Any(predicate: diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
                {
                    _loadedProjects.TryAdd(key: result.ProjectPath, value: 0);
                    foreach (var reference in result.ProjectReferences)
                    {
                        _restoreCovered.TryAdd(key: Path.GetFullPath(path: reference), value: 0);
                    }
                }

                return result;
            }
            finally
            {
                Concurrency.Release();
            }
        }

        private bool RestoreProjects(ProjectContext project, IReadOnlyList<string> projectPaths)
        {
            try
            {
                var workspacePath = Path.GetFullPath(path: project.WorkspacePath);
                var manager = GetManager(workspacePath: workspacePath);

                // Restoring a .NET Framework project with the MSBuild of the .NET SDK loses its default runtime identifiers.
                var analyzer = projectPaths
                    .Select(selector: path => manager.GetProject(projectFilePath: path))
                    .MaxBy(keySelector: candidate => candidate is not null && BuildEnvironmentCache.RequiresFrameworkMsBuild(projectFile: candidate.ProjectFile, targetFramework: null));
                if (analyzer is null)
                {
                    return false;
                }

                ApplyGlobalProperties(analyzer: analyzer, properties: CreateSolutionProperties(workspacePath: workspacePath));
                var environmentOptions = CreateEnvironmentOptions(restore: false, isInnerBuild: true);
                environmentOptions.TargetsToBuild.Clear();
                environmentOptions.TargetsToBuild.Add(item: "Restore");

                // Buildalyzer escapes the semicolons of a global property, which would turn the list into one path.
                environmentOptions.EnvironmentVariables[key: "RestoreGraphProjectInput"] = string.Join(separator: ';', values: projectPaths);
                return analyzer.Build(buildEnvironment: Environments.GetEnvironment(analyzer: analyzer, targetFramework: null, options: environmentOptions)).OverallSuccess;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return false;
            }
        }
    }

    private sealed class LoadState
    {
        public LoadState(string projectPath, bool restore, LoadSession? session)
        {
            ProjectPath = projectPath;
            ProjectDirectory = Path.GetDirectoryName(path: projectPath) ?? Environment.CurrentDirectory;
            Restore = restore;
            Session = session;
            Environments = session?.Environments ?? new BuildEnvironmentCache();
        }

        public string ProjectPath { get; }

        public bool Restore { get; }

        public LoadSession? Session { get; }

        public BuildEnvironmentCache Environments { get; }

        public string ProjectDirectory { get; set; }

        public string? TargetFramework { get; set; }

        public string? AssemblyName { get; set; }

        public bool NullableEnabled { get; set; }

        public bool ImplicitUsingsEnabled { get; set; }

#pragma warning disable IDE0028
        public HashSet<string> VisitedProjects { get; } = new(comparer: PathComparer);

        public HashSet<string> SourceFiles { get; } = new(comparer: PathComparer);

        public HashSet<string> PreprocessorSymbols { get; } = new(comparer: StringComparer.Ordinal);

        public HashSet<string> GlobalUsings { get; } = new(comparer: StringComparer.Ordinal);

        public HashSet<string> ProjectReferences { get; } = new(comparer: PathComparer);

        public HashSet<string> ReferencePaths { get; } = new(comparer: PathComparer);

        public HashSet<string> AnalyzerReferences { get; } = new(comparer: PathComparer);

        public HashSet<string> AdditionalFiles { get; } = new(comparer: PathComparer);

        public HashSet<string> AnalyzerConfigFiles { get; } = new(comparer: PathComparer);
#pragma warning restore IDE0028

        public List<GenerationDiagnostic> Diagnostics { get; } = [];

        public ProjectLoadResult ToResult() =>
            new(
                ProjectPath: ProjectPath,
                ProjectDirectory: ProjectDirectory,
                TargetFramework: TargetFramework,
                NullableEnabled: NullableEnabled,
                ImplicitUsingsEnabled: ImplicitUsingsEnabled,
                SourceFiles: SourceFiles.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                PreprocessorSymbols: PreprocessorSymbols.Order(comparer: StringComparer.Ordinal).ToArray(),
                GlobalUsings: GlobalUsings.Order(comparer: StringComparer.Ordinal).ToArray(),
                ProjectReferences: ProjectReferences.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                ReferencePaths: ReferencePaths.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                AnalyzerReferences: AnalyzerReferences.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                AdditionalFiles: AdditionalFiles.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                AnalyzerConfigFiles: AnalyzerConfigFiles.Order(comparer: StringComparer.OrdinalIgnoreCase).ToArray(),
                Diagnostics: Diagnostics.ToArray())
            {
                AssemblyName = AssemblyName,
            };
    }
}
