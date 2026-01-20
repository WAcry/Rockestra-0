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

        CancellationTokenSource? engineCts = null;

        try
        {
            engineCts = CancellationTokenSource.CreateLinkedTokenSource(flowContext.CancellationToken);

            var engineFlow = new FlowContext(
                services: flowContext.Services,
                cancellationToken: engineCts.Token,
                deadline: flowContext.Deadline,
                timeProvider: flowContext.TimeProvider,
                slotPlans: flowContext.SlotPlans)
            {
                Sink = flowContext.Sink,
            };

            var exec = new FlowExecution();
            var ctx = new BlueprintContext(flowId, engineFlow, _modules, exec);
            var outcomeTask = flow(ctx);

            if (outcomeTask.IsCompletedSuccessfully)
            {
                var outcome = outcomeTask.Result;
                var shadowTask = exec.AwaitDeferredShadowsAsync(engineFlow);

                if (shadowTask.IsCompletedSuccessfully)
                {
                    engineCts.Cancel();
                    engineCts.Dispose();
                    return new ValueTask<Outcome<TOut>>(outcome);
                }

                return AwaitDeferredShadowsAfterSyncOutcomeAsync(outcome, shadowTask, engineCts);
            }

            return AwaitWithExceptionBoundaryAndShadowAsync(outcomeTask, exec, engineFlow, engineCts, flowContext.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (engineCts is not null)
            {
                engineCts.Cancel();
                engineCts.Dispose();
            }

            return new ValueTask<Outcome<TOut>>(
                flowContext.CancellationToken.IsCancellationRequested
                    ? Outcome<TOut>.Canceled()
                    : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation));
        }
        catch (Exception)
        {
            if (engineCts is not null)
            {
                engineCts.Cancel();
                engineCts.Dispose();
            }

            return new ValueTask<Outcome<TOut>>(Outcome<TOut>.Fail(ErrorCodes.UnhandledException));
        }

        static async ValueTask<Outcome<TOut>> AwaitWithExceptionBoundaryAndShadowAsync(
            ValueTask<Outcome<TOut>> outcomeTask,
            FlowExecution exec,
            FlowContext flow,
            CancellationTokenSource engineCts,
            CancellationToken flowCancellationToken)
        {
            Outcome<TOut> outcome;
            try
            {
                outcome = await outcomeTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                outcome = flowCancellationToken.IsCancellationRequested
                    ? Outcome<TOut>.Canceled()
                    : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation);
            }
            catch (Exception)
            {
                outcome = Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
            }
            finally
            {
                try
                {
                    var shadowTask = exec.AwaitDeferredShadowsAsync(flow);
                    if (!shadowTask.IsCompletedSuccessfully)
                    {
                        await shadowTask.ConfigureAwait(false);
                    }
                }
                catch
                {
                }
                finally
                {
                    engineCts.Cancel();
                    engineCts.Dispose();
                }
            }

            return outcome;
        }

        static async ValueTask<Outcome<TOut>> AwaitDeferredShadowsAfterSyncOutcomeAsync(
            Outcome<TOut> outcome,
            ValueTask shadowTask,
            CancellationTokenSource engineCts)
        {
            try
            {
                await shadowTask.ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                engineCts.Cancel();
                engineCts.Dispose();
            }

            return outcome;
        }
    }
}
