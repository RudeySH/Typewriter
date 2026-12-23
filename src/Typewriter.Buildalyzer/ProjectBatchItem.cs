using Buildalyzer;

namespace Typewriter.Buildalyzer;

internal sealed record ProjectBatchItem(
    ProjectBatchKey Key,
    IProjectAnalyzer Analyzer,
    string TargetFramework,
    bool IsDefault);
