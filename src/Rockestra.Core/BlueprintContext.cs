namespace Rockestra.Core;

public readonly struct BlueprintContext
{
    private readonly string _flowId;
    private readonly FlowContext _flow;
    private readonly ModuleCatalog _modules;
    private readonly FlowExecution _exec;

    internal BlueprintContext(string flowId, FlowContext flow, ModuleCatalog modules, FlowExecution exec)
    {
        ArgumentException.ThrowIfNullOrEmpty(flowId);
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(exec);

        _flowId = flowId;
        _flow = flow;
        _modules = modules;
        _exec = exec;
    }

    public string FlowId => _flowId;

    public IServiceProvider Services => _flow.Services;

    public CancellationToken CancellationToken => _flow.CancellationToken;

    public DateTimeOffset Deadline => _flow.Deadline;

    public TimeProvider TimeProvider => _flow.TimeProvider;

    public CallBuilder Call(string callId, string moduleTypeId)
        => new(callId, moduleTypeId, _flow, _modules);

    public SlotBuilder Slot(string slotId)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotId);
        return new SlotBuilder(_flowId, slotId, _flow, _modules, _exec);
    }

    public void DeferShadow<T>(ValueTask<T> shadowTask, int maxExtraWaitMs)
    {
        if (maxExtraWaitMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExtraWaitMs), maxExtraWaitMs, "MaxExtraWaitMs must be > 0.");
        }

        if (shadowTask.IsCompletedSuccessfully)
        {
            return;
        }

        var task = shadowTask.AsTask();
        if (task.IsCompleted)
        {
            if (task.IsFaulted)
            {
                _ = task.Exception;
            }

            return;
        }

        _exec.Shadows.DeferEngine(task, maxExtraWaitMs);
    }

    public void DeferShadow(ValueTask shadowTask, int maxExtraWaitMs)
    {
        if (maxExtraWaitMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExtraWaitMs), maxExtraWaitMs, "MaxExtraWaitMs must be > 0.");
        }

        if (shadowTask.IsCompletedSuccessfully)
        {
            return;
        }

        var task = shadowTask.AsTask();
        if (task.IsCompleted)
        {
            if (task.IsFaulted)
            {
                _ = task.Exception;
            }

            return;
        }

        _exec.Shadows.DeferEngine(task, maxExtraWaitMs);
    }

    public void DeferShadow(Task shadowTask, int maxExtraWaitMs)
    {
        ArgumentNullException.ThrowIfNull(shadowTask);

        if (maxExtraWaitMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExtraWaitMs), maxExtraWaitMs, "MaxExtraWaitMs must be > 0.");
        }

        if (shadowTask.IsCompleted)
        {
            if (shadowTask.IsFaulted)
            {
                _ = shadowTask.Exception;
            }

            return;
        }

        _exec.Shadows.DeferEngine(shadowTask, maxExtraWaitMs);
    }

    public BlueprintShadows Shadows => new(_flow, _exec);
}

public readonly struct BlueprintShadows
{
    private readonly FlowContext _flow;
    private readonly FlowExecution _exec;

    internal BlueprintShadows(FlowContext flow, FlowExecution exec)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(exec);
        _flow = flow;
        _exec = exec;
    }

    public ValueTask FlushAsync(int? capMsOverride = null)
        => _exec.FlushShadowsAsync(_flow, capMsOverride);
}

public readonly struct CallBuilder
{
    private readonly string _callId;
    private readonly string _moduleTypeId;
    private readonly FlowContext _flow;
    private readonly ModuleCatalog _modules;

    internal CallBuilder(string callId, string moduleTypeId, FlowContext flow, ModuleCatalog modules)
    {
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(modules);

        _callId = callId;
        _moduleTypeId = moduleTypeId;
        _flow = flow;
        _modules = modules;
    }

    public CallBuilderWithArgs<TArgs> With<TArgs>(TArgs args)
        where TArgs : notnull
    {
        if (args is null)
        {
            throw new ArgumentNullException(nameof(args));
        }

        return new CallBuilderWithArgs<TArgs>(_callId, _moduleTypeId, args, _flow, _modules);
    }
}

public readonly struct CallBuilderWithArgs<TArgs>
    where TArgs : notnull
{
    private readonly string _callId;
    private readonly string _moduleTypeId;
    private readonly TArgs _args;
    private readonly FlowContext _flow;
    private readonly ModuleCatalog _modules;

    internal CallBuilderWithArgs(string callId, string moduleTypeId, TArgs args, FlowContext flow, ModuleCatalog modules)
    {
        _callId = callId;
        _moduleTypeId = moduleTypeId;
        _args = args;
        _flow = flow;
        _modules = modules;
    }

    public ValueTask<Outcome<T>> Invoke<T>(T input)
    {
        var entry = _modules.Get<TArgs, T, T>(_moduleTypeId);

        var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(_flow.CancellationToken);

        try
        {
            var ctx = new ModuleContext<TArgs, T>(
                callId: _callId,
                moduleTypeId: _moduleTypeId,
                args: _args,
                input,
                _flow,
                attemptCts.Token);

            var task = entry.ExecuteAsync(ctx);
            if (task.IsCompletedSuccessfully)
            {
                attemptCts.Dispose();
                return new ValueTask<Outcome<T>>(task.Result);
            }

            return AwaitAndDisposeAsync(task, attemptCts);
        }
        catch
        {
            attemptCts.Dispose();
            throw;
        }

        static async ValueTask<Outcome<T>> AwaitAndDisposeAsync(ValueTask<Outcome<T>> task, CancellationTokenSource attemptCts)
        {
            try
            {
                return await task.ConfigureAwait(false);
            }
            finally
            {
                attemptCts.Dispose();
            }
        }
    }

    public ValueTask<Outcome<TOut>> Invoke<TIn, TOut>(TIn input)
    {
        var entry = _modules.Get<TArgs, TIn, TOut>(_moduleTypeId);

        var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(_flow.CancellationToken);

        try
        {
            var ctx = new ModuleContext<TArgs, TIn>(
                callId: _callId,
                moduleTypeId: _moduleTypeId,
                args: _args,
                input,
                _flow,
                attemptCts.Token);

            var task = entry.ExecuteAsync(ctx);
            if (task.IsCompletedSuccessfully)
            {
                attemptCts.Dispose();
                return new ValueTask<Outcome<TOut>>(task.Result);
            }

            return AwaitAndDisposeAsync(task, attemptCts);
        }
        catch
        {
            attemptCts.Dispose();
            throw;
        }

        static async ValueTask<Outcome<TOut>> AwaitAndDisposeAsync(ValueTask<Outcome<TOut>> task, CancellationTokenSource attemptCts)
        {
            try
            {
                return await task.ConfigureAwait(false);
            }
            finally
            {
                attemptCts.Dispose();
            }
        }
    }
}
