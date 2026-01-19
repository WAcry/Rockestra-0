namespace Rockestra.Core;

public interface IFlowAttributes
{
    bool TryGet(string key, out string value);
}

