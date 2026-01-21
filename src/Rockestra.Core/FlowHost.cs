namespace Rockestra.Core;

using System.Diagnostics;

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

        flowContext.ExecExplainSink?.SetRequestSummary(flowId, ComputeRemainingDeadlineMs(flowContext.TimeProvider, flowContext.Deadline));

        var (slotPlans, planMetadata) = CaptureRequestPlanSnapshot(flowContext);
        var flow = _flows.Get<TOut>(flowId);

        var parentContext = Activity.Current?.Context ?? default;
        Activity? flowActivity = null;
        if (RockestraTelemetry.ActivitySource.HasListeners())
        {
            flowActivity = RockestraTelemetry.ActivitySource.StartActivity(
                RockestraTelemetry.ActivityNames.Flow,
                ActivityKind.Internal,
                parentContext);
            if (flowActivity is not null)
            {
                flowActivity.SetTag(RockestraTelemetry.AttributeKeys.FlowId, flowId);
                RockestraTelemetry.ApplyPlanMetadata(flowActivity, in planMetadata);
            }
        }

        var traceParentContext = flowActivity?.Context ?? parentContext;
        var flowStartTimestamp = RockestraTelemetry.Metrics.FlowDurationMs.Enabled ? flowContext.TimeProvider.GetTimestamp() : 0;

        CancellationTokenSource? engineCts = null;
        FlowContext? engineFlow = null;
        FlowExecution? exec = null;

        ValueTask<Outcome<TOut>> outcomeTask;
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

            exec = new FlowExecution(traceParentContext);
            var ctx = new BlueprintContext(flowId, engineFlow, _modules, exec);
            outcomeTask = flow(ctx);

            if (outcomeTask.IsCompletedSuccessfully)
            {
                var outcome = outcomeTask.Result;
                var shadowTask = exec.JoinShadowsAtFlowEndAsync(engineFlow, engineCts);

                if (shadowTask.IsCompletedSuccessfully)
                {
                    engineCts.Cancel();
                    engineCts.Dispose();
                    outcomeTask = new ValueTask<Outcome<TOut>>(outcome);
                }
                else
                {
                    outcomeTask = AwaitDeferredShadowsAfterSyncOutcomeAsync(outcome, shadowTask, engineCts);
                }
            }
            else
            {
                outcomeTask = AwaitWithExceptionBoundaryAndShadowAsync(outcomeTask, exec, engineFlow, engineCts, flowContext.CancellationToken, flowActivity);
            }
        }
        catch (OperationCanceledException)
        {
            var outcome =
                flowContext.CancellationToken.IsCancellationRequested
                    ? Outcome<TOut>.Canceled()
                    : Outcome<TOut>.Fail(ErrorCodes.UnexpectedCancellation);

            outcomeTask = AwaitDeferredShadowsAfterFailureAsync(outcome, exec, engineFlow, engineCts);
        }
        catch (Exception ex)
        {
            RockestraTelemetry.RecordException(flowActivity, ex);
            var outcome = Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
            outcomeTask = AwaitDeferredShadowsAfterFailureAsync(outcome, exec, engineFlow, engineCts);
        }

        if (flowActivity is null && !RockestraTelemetry.Metrics.FlowOutcome.Enabled && !RockestraTelemetry.Metrics.FlowDurationMs.Enabled)
        {
            return outcomeTask;
        }

        return FinalizeFlowOutcomeTask(outcomeTask, flowActivity, flowStartTimestamp, flowContext.TimeProvider);

        static async ValueTask<Outcome<TOut>> AwaitWithExceptionBoundaryAndShadowAsync(
            ValueTask<Outcome<TOut>> outcomeTask,
            FlowExecution exec,
            FlowContext flow,
            CancellationTokenSource engineCts,
            CancellationToken flowCancellationToken,
            Activity? flowActivity)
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
            catch (Exception ex)
            {
                RockestraTelemetry.RecordException(flowActivity, ex);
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

        static ValueTask<Outcome<TOut>> FinalizeFlowOutcomeTask(
            ValueTask<Outcome<TOut>> task,
            Activity? flowActivity,
            long flowStartTimestamp,
            TimeProvider timeProvider)
        {
            if (task.IsCompletedSuccessfully)
            {
                return new ValueTask<Outcome<TOut>>(FinalizeFlowOutcomeValue(task.Result, flowActivity, flowStartTimestamp, timeProvider));
            }

            return AwaitFinalizeAsync(task, flowActivity, flowStartTimestamp, timeProvider);

            static async ValueTask<Outcome<TOut>> AwaitFinalizeAsync(
                ValueTask<Outcome<TOut>> task,
                Activity? flowActivity,
                long flowStartTimestamp,
                TimeProvider timeProvider)
            {
                Outcome<TOut> outcome;
                try
                {
                    outcome = await task.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    RockestraTelemetry.RecordException(flowActivity, ex);
                    outcome = Outcome<TOut>.Fail(ErrorCodes.UnhandledException);
                }

                return FinalizeFlowOutcomeValue(outcome, flowActivity, flowStartTimestamp, timeProvider);
            }
        }

        static Outcome<TOut> FinalizeFlowOutcomeValue(
            Outcome<TOut> outcome,
            Activity? flowActivity,
            long flowStartTimestamp,
            TimeProvider timeProvider)
        {
            RockestraTelemetry.ApplyOutcome(flowActivity, outcome.Kind, outcome.Code);

            var durationMs = flowStartTimestamp == 0 ? 0 : timeProvider.GetElapsedTime(flowStartTimestamp).TotalMilliseconds;
            RockestraTelemetry.RecordFlowMetrics(durationMs, outcome.Kind);

            flowActivity?.Dispose();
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

        static int ComputeRemainingDeadlineMs(TimeProvider timeProvider, DateTimeOffset deadline)
        {
            var remaining = deadline - timeProvider.GetUtcNow();
            var ms = (long)remaining.TotalMilliseconds;
            if (ms <= 0)
            {
                return 0;
            }

            if (ms >= int.MaxValue)
            {
                return int.MaxValue;
            }

            return (int)ms;
        }
    }
}
