using AwesomeAssertions;
using Xunit;

namespace Typewriter.Buildalyzer.Tests;

public sealed class FrameworkMsBuildLocatorTests : IDisposable
{
    private readonly string _directory = Path.Combine(path1: Path.GetTempPath(), path2: "Typewriter.MsBuild-" + Guid.NewGuid().ToString(format: "N"));

    public void Dispose() => Directory.Delete(path: _directory, recursive: true);

    [Fact]
    public async Task FindLatestReturnsTheNewestMsBuildOfAllInstallations()
    {
        await AddMsBuildAsync(path: "x86/Microsoft Visual Studio/2019/BuildTools/MSBuild/Current/Bin", age: 3);
        await AddMsBuildAsync(path: "x64/Microsoft Visual Studio/2022/Community/MSBuild/Current/Bin", age: 2);
        await AddMsBuildAsync(path: "x64/Microsoft Visual Studio/18/Community/MSBuild/Current/Bin/amd64", age: 1);
        var expected = await AddMsBuildAsync(path: "x64/Microsoft Visual Studio/18/Community/MSBuild/Current/Bin", age: 0);

        FrameworkMsBuildLocator.FindLatest(programFilesPaths: [GetPath(path: "x86"), GetPath(path: "x64"), string.Empty]).Should().Be(expected);
    }

    [Fact]
    public void FindLatestReturnsNullWithoutVisualStudio()
    {
        Directory.CreateDirectory(path: _directory);

        FrameworkMsBuildLocator.FindLatest(programFilesPaths: [_directory, GetPath(path: "missing")]).Should().BeNull();
    }

    private string GetPath(string path) => Path.GetFullPath(path: Path.Combine(path1: _directory, path2: path));

    private async Task<string> AddMsBuildAsync(string path, int age)
    {
        var directory = Directory.CreateDirectory(path: GetPath(path: path));
        var filePath = Path.Combine(path1: directory.FullName, path2: "MSBuild.exe");
        await File.WriteAllTextAsync(path: filePath, contents: string.Empty);
        File.SetLastWriteTimeUtc(path: filePath, lastWriteTimeUtc: new DateTime(year: 2026, month: 1, day: 10, hour: 0, minute: 0, second: 0, kind: DateTimeKind.Utc).AddDays(value: -age));
        return filePath;
    }
}
