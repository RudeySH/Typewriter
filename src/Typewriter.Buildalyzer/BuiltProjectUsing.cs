namespace Typewriter.Buildalyzer;

internal sealed record BuiltProjectUsing(
    string Name,
    string? Alias,
    string? Static);
