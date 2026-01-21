namespace Rockestra.Core;

internal static class ExecExplainValueTaskExtensions
{
    public static ValueTask<Outcome<T>> RecordPipelineStepResultOnCompletion<T>(
        this ValueTask<Outcome<T>> task,
        ExecExplainSink? execExplain,
        TimeProvider timeProvider,
        long startTimestamp,
        string slotId,
        string stepId)
    {
        if (execExplain is null)
        {
            return task;
        }

        if (task.IsCompletedSuccessfully)
        {
            var outcome = task.Result;
            execExplain.RecordPipelineStepResult(
                slotId,
                stepId,
                latencyMs: (int)timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds,
                new OutcomeInfo(outcome.Kind, NormalizeOutcomeCode(outcome.Code)));
            return new ValueTask<Outcome<T>>(outcome);
        }

        return AwaitAndRecordAsync(task, execExplain, timeProvider, startTimestamp, slotId, stepId);

        static async ValueTask<Outcome<T>> AwaitAndRecordAsync(
            ValueTask<Outcome<T>> task,
            ExecExplainSink execExplain,
            TimeProvider timeProvider,
            long startTimestamp,
            string slotId,
            string stepId)
        {
            var outcome = await task.ConfigureAwait(false);
            execExplain.RecordPipelineStepResult(
                slotId,
                stepId,
                latencyMs: (int)timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds,
                new OutcomeInfo(outcome.Kind, NormalizeOutcomeCode(outcome.Code)));
            return outcome;
        }
    }

    private static string? NormalizeOutcomeCode(string code) => string.IsNullOrEmpty(code) ? null : code;
}

