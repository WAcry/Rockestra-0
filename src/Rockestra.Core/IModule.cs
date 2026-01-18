namespace Rockestra.Core;

public interface IModule<TArgs, TIn, TOut>
{
    ValueTask<Outcome<TOut>> ExecuteAsync(ModuleContext<TArgs, TIn> ctx);
}

