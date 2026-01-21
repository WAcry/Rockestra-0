using System.Diagnostics;

namespace Rockestra.Core.Tests;

public sealed class ExecExplainSamplingTests
{
    private sealed class AttributesServiceProvider(IFlowAttributes attrs) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IFlowAttributes) ? attrs : null;
    }

    private sealed class TestFlowAttributes(Dictionary<string, string> values) : IFlowAttributes
    {
        public bool TryGet(string key, out string value)
        {
            if (values.TryGetValue(key, out var v))
            {
                value = v;
                return true;
            }

            value = string.Empty;
            return false;
        }
    }

    [Fact]
    public void Deterministic_sampling_is_stable_and_matches_bucket()
    {
        const string hashAttr = "user_id";
        const string salt = "exec_explain_exp_a";
        const int sampleRate = 50;

        var sampledSubject = FindSubject(bucket => bucket < sampleRate, salt);
        var notSampledSubject = FindSubject(bucket => bucket >= sampleRate, salt);

        AssertDeterministicSampling(hashAttr, salt, sampleRate, sampledSubject, expectedSampled: true);
        AssertDeterministicSampling(hashAttr, salt, sampleRate, notSampledSubject, expectedSampled: false);
    }

    [Fact]
    public void Does_not_sample_when_hash_attr_value_is_missing_or_empty()
    {
        const string hashAttr = "user_id";
        const string salt = "exec_explain_exp_a";

        var missingFlow = CreateFlow(attrs: new TestFlowAttributes(new Dictionary<string, string>()));
        Assert.False(missingFlow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate: 100, hashAttr, salt));
        Assert.False(missingFlow.TryGetExecExplain(out _));

        var emptyFlow = CreateFlow(attrs: new TestFlowAttributes(new Dictionary<string, string> { [hashAttr] = string.Empty }));
        Assert.False(emptyFlow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate: 100, hashAttr, salt));
        Assert.False(emptyFlow.TryGetExecExplain(out _));
    }

    [Fact]
    public void Fails_fast_on_invalid_configuration()
    {
        var flow = CreateFlow(attrs: new TestFlowAttributes(new Dictionary<string, string> { ["user_id"] = "user-1" }));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            flow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate: -1, hashAttr: "user_id", salt: "s"));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            flow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate: 101, hashAttr: "user_id", salt: "s"));

        Assert.Throws<ArgumentException>(() =>
            flow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate: 50, hashAttr: string.Empty, salt: "s"));

        Assert.Throws<ArgumentException>(() =>
            flow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate: 50, hashAttr: "user_id", salt: string.Empty));
    }

    [Fact]
    public void Activity_propagation_only_clamps_standard_to_basic()
    {
        const string hashAttr = "user_id";
        const string salt = "exec_explain_exp_a";

        using var source = new ActivitySource($"Rockestra.Core.Tests.ExecExplainSampling.{Guid.NewGuid():N}");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => ReferenceEquals(s, source),
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.PropagationData,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity("test") ?? throw new InvalidOperationException("Expected an Activity to be created.");
        Assert.False(activity.Recorded);
        Assert.False(activity.IsAllDataRequested);

        var flow = CreateFlow(attrs: new TestFlowAttributes(new Dictionary<string, string> { [hashAttr] = "user-1" }));
        Assert.True(flow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate: 100, hashAttr, salt));

        Assert.True(flow.TryGetExecExplain(out var explain));
        Assert.Equal(ExplainLevel.Basic, explain.Level);
    }

    [Fact]
    public void Activity_all_data_and_recorded_allows_standard()
    {
        const string hashAttr = "user_id";
        const string salt = "exec_explain_exp_a";

        using var source = new ActivitySource($"Rockestra.Core.Tests.ExecExplainSampling.{Guid.NewGuid():N}");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => ReferenceEquals(s, source),
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity("test") ?? throw new InvalidOperationException("Expected an Activity to be created.");
        Assert.True(activity.Recorded);
        Assert.True(activity.IsAllDataRequested);

        var flow = CreateFlow(attrs: new TestFlowAttributes(new Dictionary<string, string> { [hashAttr] = "user-1" }));
        Assert.True(flow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate: 100, hashAttr, salt));

        Assert.True(flow.TryGetExecExplain(out var explain));
        Assert.Equal(ExplainLevel.Standard, explain.Level);
    }

    [Fact]
    public void Activity_all_data_and_recorded_allows_full()
    {
        const string hashAttr = "user_id";
        const string salt = "exec_explain_exp_a";

        using var source = new ActivitySource($"Rockestra.Core.Tests.ExecExplainSampling.{Guid.NewGuid():N}");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => ReferenceEquals(s, source),
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity("test") ?? throw new InvalidOperationException("Expected an Activity to be created.");
        Assert.True(activity.Recorded);
        Assert.True(activity.IsAllDataRequested);

        var flow = CreateFlow(attrs: new TestFlowAttributes(new Dictionary<string, string> { [hashAttr] = "user-1" }));
        Assert.True(flow.TryEnableExecExplainDeterministicSampling(ExplainLevel.Full, sampleRate: 100, hashAttr, salt));

        Assert.True(flow.TryGetExecExplain(out var explain));
        Assert.Equal(ExplainLevel.Full, explain.Level);
    }

    private static void AssertDeterministicSampling(string hashAttr, string salt, int sampleRate, string subject, bool expectedSampled)
    {
        var expectedBucket = ComputeBucket100(salt, subject);
        Assert.Equal(expectedSampled, expectedBucket < sampleRate);

        var first = CreateFlow(attrs: new TestFlowAttributes(new Dictionary<string, string> { [hashAttr] = subject }));
        var second = CreateFlow(attrs: new TestFlowAttributes(new Dictionary<string, string> { [hashAttr] = subject }));

        var firstSampled = first.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate, hashAttr, salt);
        var secondSampled = second.TryEnableExecExplainDeterministicSampling(ExplainLevel.Standard, sampleRate, hashAttr, salt);

        Assert.Equal(expectedSampled, firstSampled);
        Assert.Equal(expectedSampled, secondSampled);

        Assert.Equal(expectedSampled, first.TryGetExecExplain(out var explain1));
        Assert.Equal(expectedSampled, second.TryGetExecExplain(out var explain2));

        if (expectedSampled)
        {
            Assert.Equal(ExplainLevel.Standard, explain1.Level);
            Assert.Equal(ExplainLevel.Standard, explain2.Level);
        }
    }

    private static FlowContext CreateFlow(IFlowAttributes attrs)
        => new(
            services: new AttributesServiceProvider(attrs),
            cancellationToken: CancellationToken.None,
            deadline: new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            timeProvider: TimeProvider.System);

    private static string FindSubject(Func<int, bool> predicate, string salt)
    {
        for (var i = 0; i < 10_000; i++)
        {
            var subject = $"user-{i}";
            var bucket = ComputeBucket100(salt, subject);
            if (predicate(bucket))
            {
                return subject;
            }
        }

        throw new InvalidOperationException("Failed to find a subject that matches the predicate.");
    }

    private static int ComputeBucket100(string salt, string subject)
        => (int)(ComputeFnv1a64(salt, subject) % 100);

    private static ulong ComputeFnv1a64(string salt, string subject)
    {
        const ulong offset = 14695981039346656037;

        var hash = offset;
        hash = Add(hash, salt);
        hash = Add(hash, "|");
        hash = Add(hash, subject);
        return hash;
    }

    private static ulong Add(ulong hash, string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            hash ^= (byte)c;
            hash *= 1099511628211;
            hash ^= (byte)(c >> 8);
            hash *= 1099511628211;
        }

        return hash;
    }
}
