namespace Rockestra.Core;

public enum SlotKind : byte
{
    Unset = 0,
    Parallel = 1,
    Pipeline = 2,
}

public readonly struct SlotShape : IEquatable<SlotShape>
{
    private readonly SlotKind _kind;
    private readonly Type _inputType;
    private readonly Type _outputType;

    private SlotShape(SlotKind kind, Type inputType, Type outputType)
    {
        _kind = kind;
        _inputType = inputType;
        _outputType = outputType;
    }

    public SlotKind Kind => _kind;

    public Type InputType => _inputType;

    public Type OutputType => _outputType;

    public bool IsUnset => _kind == SlotKind.Unset;

    public static SlotShape Parallel<TIn, TOut>() => new(SlotKind.Parallel, typeof(TIn), typeof(TOut));

    public static SlotShape Pipeline<TStart, TEnd>() => new(SlotKind.Pipeline, typeof(TStart), typeof(TEnd));

    public bool Equals(SlotShape other)
        => _kind == other._kind && _inputType == other._inputType && _outputType == other._outputType;

    public override bool Equals(object? obj) => obj is SlotShape other && Equals(other);

    public override int GetHashCode() => HashCode.Combine((int)_kind, _inputType, _outputType);

    public static bool operator ==(SlotShape left, SlotShape right) => left.Equals(right);

    public static bool operator !=(SlotShape left, SlotShape right) => !left.Equals(right);
}

public sealed class SafetyBudgets
{
    public int? MaxCallsHard { get; init; }

    public int? MaxConcurrencyHard { get; init; }

    public int? MaxRetryAttemptsHard { get; init; }

    public int? MaxHedgesHard { get; init; }

    public int? MaxTimeoutMsHard { get; init; }
}

public sealed class SelectionConstraints
{
    public string[]? AllowedKinds { get; init; }

    public string[]? AllowedModuleTypes { get; init; }
}

public sealed class SlotGuardrails
{
    public SlotShape Shape { get; init; }

    public SafetyBudgets? SafetyBudgets { get; init; }

    public SelectionConstraints? SelectionConstraints { get; init; }

    public void Validate()
    {
        if (Shape.IsUnset)
        {
            throw new InvalidOperationException("Guardrails Shape must be set.");
        }

        ValidateSafetyBudgets(SafetyBudgets);
        ValidateSelectionConstraints(SelectionConstraints);
    }

    public void EnsureShape(SlotShape expectedShape)
    {
        Validate();

        if (Shape != expectedShape)
        {
            throw new InvalidOperationException(
                $"Guardrails shape mismatch. Expected='{expectedShape.Kind}<{expectedShape.InputType.Name},{expectedShape.OutputType.Name}>' " +
                $"Actual='{Shape.Kind}<{Shape.InputType.Name},{Shape.OutputType.Name}>'.");
        }
    }

    public void EnsureMaxCallsHard(int callCount)
    {
        Validate();

        if (callCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(callCount), callCount, "Call count must be non-negative.");
        }

        var maxCalls = SafetyBudgets?.MaxCallsHard;
        if (maxCalls is not null && callCount > maxCalls.Value)
        {
            throw new InvalidOperationException(
                $"Slot violates guardrails hard cap. calls={callCount}, max_calls_hard={maxCalls.Value}.");
        }
    }

    private static void ValidateSafetyBudgets(SafetyBudgets? budgets)
    {
        if (budgets is null)
        {
            return;
        }

        ValidateNonNegative(budgets.MaxRetryAttemptsHard, nameof(SafetyBudgets.MaxRetryAttemptsHard));
        ValidateNonNegative(budgets.MaxHedgesHard, nameof(SafetyBudgets.MaxHedgesHard));

        ValidatePositiveWhenSet(budgets.MaxCallsHard, nameof(SafetyBudgets.MaxCallsHard));
        ValidatePositiveWhenSet(budgets.MaxConcurrencyHard, nameof(SafetyBudgets.MaxConcurrencyHard));
        ValidatePositiveWhenSet(budgets.MaxTimeoutMsHard, nameof(SafetyBudgets.MaxTimeoutMsHard));
    }

    private static void ValidateSelectionConstraints(SelectionConstraints? constraints)
    {
        if (constraints is null)
        {
            return;
        }

        ValidateStrings(constraints.AllowedKinds, nameof(SelectionConstraints.AllowedKinds));
        ValidateStrings(constraints.AllowedModuleTypes, nameof(SelectionConstraints.AllowedModuleTypes));
    }

    private static void ValidateStrings(string[]? values, string name)
    {
        if (values is null)
        {
            return;
        }

        for (var i = 0; i < values.Length; i++)
        {
            if (string.IsNullOrEmpty(values[i]))
            {
                throw new InvalidOperationException($"Guardrails '{name}' cannot contain null/empty values. index={i}.");
            }
        }
    }

    private static void ValidatePositiveWhenSet(int? value, string name)
    {
        if (value is null)
        {
            return;
        }

        if (value.Value <= 0)
        {
            throw new InvalidOperationException($"Guardrails '{name}' must be > 0 when set. Actual={value.Value}.");
        }
    }

    private static void ValidateNonNegative(int? value, string name)
    {
        if (value is null)
        {
            return;
        }

        if (value.Value < 0)
        {
            throw new InvalidOperationException($"Guardrails '{name}' must be >= 0 when set. Actual={value.Value}.");
        }
    }
}

