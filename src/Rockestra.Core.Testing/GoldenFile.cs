using System.Runtime.CompilerServices;
using System.Text;

namespace Rockestra.Core.Testing;

public static class GoldenFile
{
    public static void AssertEqual(
        string actual,
        string relativeGoldenPath,
        [CallerFilePath] string callerFilePath = "")
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(relativeGoldenPath);

        var baseDir = Path.GetDirectoryName(callerFilePath);
        if (string.IsNullOrEmpty(baseDir))
        {
            throw new InvalidOperationException("Unable to determine the test source directory.");
        }

        var expectedPath = Path.GetFullPath(Path.Combine(baseDir, relativeGoldenPath));
        if (!File.Exists(expectedPath))
        {
            throw new FileNotFoundException(
                $"Golden file not found at '{expectedPath}'.",
                expectedPath);
        }

        var expected = File.ReadAllText(expectedPath, Encoding.UTF8);
        if (!string.Equals(Normalize(expected), Normalize(actual), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Golden file mismatch: '{expectedPath}'. Update the file if the change is intended.");
        }
    }

    private static string Normalize(string value) => value.ReplaceLineEndings("\n").TrimEnd();
}
