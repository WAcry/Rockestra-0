using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Rockestra.ConfigDsl;

namespace Rockestra.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        BenchmarkRunner.Run<SnakeCaseBenchmarks>();
    }
}

[MemoryDiagnoser]
public sealed class SnakeCaseBenchmarks
{
    [Benchmark]
    public string FlowId() => SnakeCase.Convert("FlowId");

    [Benchmark]
    public string HttpRequest() => SnakeCase.Convert("HTTPRequest");
}
