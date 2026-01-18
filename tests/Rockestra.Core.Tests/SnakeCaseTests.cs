using Rockestra.ConfigDsl;

namespace Rockestra.Core.Tests;

public sealed class SnakeCaseTests
{
    [Theory]
    [InlineData("FlowId", "flow_id")]
    [InlineData("HTTPRequest", "http_request")]
    [InlineData("URL", "url")]
    [InlineData("Already_Snake", "already_snake")]
    public void Convert_produces_lower_snake_case(string input, string expected)
    {
        Assert.Equal(expected, SnakeCase.Convert(input));
    }
}
