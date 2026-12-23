namespace Typewriter.Buildalyzer;

internal sealed record ProjectBatchKey(
    string ProjectPath,
    string TargetFramework);
