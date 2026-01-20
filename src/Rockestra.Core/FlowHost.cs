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

        var (slotPlans, planMetadata) = CaptureRequestPlanSnapshot(flowContext);
        var flow = _flows.Get<TOut>(flowId);

        CancellationTokenSource? engineCts = null;
        FlowContext? engineFlow = null;
        FlowExecution? exec = null;

        try
        {
            engineCts = CancellationTokenSource.CreateLinkedTokenSource(flowContext.CancellationToken);

            engineFlow = new FlowContext(
                services: flowContext.Services,
                cancellationToken: engineCts.Token,
                deadline: flowContext.Deadline,
                timeProvider: flowContext.TimeProvider,
                slotPlans: slotPlans)
            {
                Sink = flowContext.Sink,
                PlanMetadata = planMetadata,
            };

            exec = new FlowExecution();
            var ctx = new BlueprintContext(flowId, engineFlow, _modules, exec);
            var outcomeTask = flow(ctx);

            if (outcomeTask.IsCompletedSuccessfully)
            {
                var outcome = outcomeTask.Result;
                var shadowTask = exec.JoinShadowsAtFlowEndAsync(engineFlow, engineCts);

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
            var outcome =
                flowContext.CancellationToken.IsCancellationRequested
                    ? Outcome<TOut>.Canceled()
                    : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation);

            return AwaitDeferredShadowsAfterFailureAsync(outcome, exec, engineFlow, engineCts);
        }
        catch (Exception)
        {
            var outcome = Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
            return AwaitDeferredShadowsAfterFailureAsync(outcome, exec, engineFlow, engineCts);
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
                    var shadowTask = exec.JoinShadowsAtFlowEndAsync(flow, engineCts);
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

        static ValueTask<Outcome<TOut>> AwaitDeferredShadowsAfterFailureAsync(
            Outcome<TOut> outcome,
            FlowExecution? exec,
            FlowContext? flow,
            CancellationTokenSource? engineCts)
        {
            if (engineCts is null)
            {
                return new ValueTask<Outcome<TOut>>(outcome);
            }

            if (exec is null || flow is null)
            {
                engineCts.Cancel();
                engineCts.Dispose();
                return new ValueTask<Outcome<TOut>>(outcome);
            }

            ValueTask shadowTask;
            try
            {
                shadowTask = exec.JoinShadowsAtFlowEndAsync(flow, engineCts);
            }
            catch
            {
                engineCts.Cancel();
                engineCts.Dispose();
                return new ValueTask<Outcome<TOut>>(outcome);
            }

            if (shadowTask.IsCompletedSuccessfully)
            {
                engineCts.Cancel();
                engineCts.Dispose();
                return new ValueTask<Outcome<TOut>>(outcome);
            }

            return AwaitDeferredShadowsAfterFailureCoreAsync(outcome, shadowTask, engineCts);

            static async ValueTask<Outcome<TOut>> AwaitDeferredShadowsAfterFailureCoreAsync(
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

        static (ISlotPlanProvider SlotPlans, PlanMetadata PlanMetadata) CaptureRequestPlanSnapshot(FlowContext flowContext)
        {
            var slotPlans = flowContext.SlotPlans;
            var planMetadata = flowContext.PlanMetadata;

            if (slotPlans is PlanManager planManager)
            {
                var planInstance = planManager.Active;
                return (planInstance, planInstance.Metadata);
            }

            if (slotPlans is PlanInstance planInstance2)
            {
                return (slotPlans, planInstance2.Metadata);
            }

            return (slotPlans, planMetadata);
        }
    }
}
