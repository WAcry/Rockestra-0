namespace Rockestra.Core;

internal static class FlowAttributesProvider
{
    public static IFlowAttributes Empty => EmptyFlowAttributes.Instance;

    public static IFlowAttributes Get(FlowContext flow)
    {
        var attrs = flow.Services.GetService(typeof(IFlowAttributes)) as IFlowAttributes;
        return attrs ?? EmptyFlowAttributes.Instance;
    }

    private sealed class EmptyFlowAttributes : IFlowAttributes
    {
        public static readonly EmptyFlowAttributes Instance = new();

        public bool TryGet(string key, out string value)
        {
            value = string.Empty;
            return false;
        }
    }
}
