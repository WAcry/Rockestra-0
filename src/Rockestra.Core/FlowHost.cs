namespace Rockestra.Core;

public sealed class FlowHost
{
    private readonly FlowRegistry _flows;
    private readonly ModuleCatalog _modules;

    public FlowHost(FlowRegistry flows, ModuleCatalog modules)
    {
        ArgumentNullException.ThrowIfNull(flows);
        ArgumentNullException.ThrowIfNull(modules);

        _flows = flows;
        _modules = modules;
    }

    public ValueTask<Outcome<TOut>> ExecuteAsync<TOut>(string flowId, FlowContext flowContext)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        ArgumentNullException.ThrowIfNull(flowContext);

        var flow = _flows.Get<TOut>(flowId);

        try
        {
            var exec = new FlowExecution();
            var ctx = new BlueprintContext(flowId, flowContext, _modules, exec);
            var outcomeTask = flow(ctx);

            if (!outcomeTask.IsCompletedSuccessfully)
            {
                return AwaitWithExceptionBoundaryAsync(outcomeTask);
            }

            return new ValueTask<Outcome<TOut>>(outcomeTask.Result);
        }
        catch (Exception)
        {
            return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Fail(ErrorCodes.UnhandledException));
        }

        static async ValueTask<Outcome<TOut>> AwaitWithExceptionBoundaryAsync(ValueTask<Outcome<TOut>> outcomeTask)
        {
            try
            {
                return await outcomeTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                return Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
            }
        }
    }
}
