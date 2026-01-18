using Rockestra.Tooling;

namespace Rockestra.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("Rockestra CLI (placeholder)");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  rockestra --version");
            return 0;
        }

        if (args[0] is "-v" or "--version")
        {
            Console.WriteLine(ToolingInfo.Version);
            return 0;
        }

        Console.Error.WriteLine($"Unknown argument: {args[0]}");
        return 2;
    }
}
