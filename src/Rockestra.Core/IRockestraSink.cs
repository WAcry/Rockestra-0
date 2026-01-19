namespace Rockestra.Core;

public interface IRockestraSink
{
    void Write<TEvent>(in TEvent evt);
}

