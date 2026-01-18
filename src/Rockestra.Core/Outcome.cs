namespace Rockestra.Core;

public readonly struct Outcome<T>
{
    private const string DefaultCanceledCode = "canceled";
    private const string DefaultRejectedCode = "rejected";
    private const string DefaultSkippedCode = "skipped";
    private const string DefaultTimeoutCode = "timeout";

    private readonly OutcomeKind _kind;
    private readonly string? _code;
    private readonly T _value;

    private Outcome(OutcomeKind kind, string? code, T value)
    {
        _kind = kind;
        _code = code;
        _value = value;
    }

    public OutcomeKind Kind => _kind;

    public bool IsOk => _kind is OutcomeKind.Ok or OutcomeKind.Fallback;

    public bool IsUnset => _kind is OutcomeKind.Unset;

    public T Value
    {
        get
        {
            if (IsOk)
            {
                return _value;
            }

            ThrowNoValue(_kind);
            return default!;
        }
    }

    public string Code
    {
        get
        {
            if (_kind == OutcomeKind.Unset)
            {
                ThrowUnsetAccess(nameof(Code));
            }

            return _code ?? string.Empty;
        }
    }

    public static Outcome<T> Ok(T value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        return new Outcome<T>(OutcomeKind.Ok, code: null, value);
    }

    public static Outcome<T> Fallback(T value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        return new Outcome<T>(OutcomeKind.Fallback, code: null, value);
    }

    public static Outcome<T> Fail(string code)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        return new Outcome<T>(OutcomeKind.Fail, code, value: default!);
    }

    public static Outcome<T> Timeout(string? code = null)
    {
        code ??= DefaultTimeoutCode;
        ArgumentException.ThrowIfNullOrEmpty(code);
        return new Outcome<T>(OutcomeKind.Timeout, code, value: default!);
    }

    public static Outcome<T> Rejected(string? code = null)
    {
        code ??= DefaultRejectedCode;
        ArgumentException.ThrowIfNullOrEmpty(code);
        return new Outcome<T>(OutcomeKind.Rejected, code, value: default!);
    }

    public static Outcome<T> Skipped(string? code = null)
    {
        code ??= DefaultSkippedCode;
        ArgumentException.ThrowIfNullOrEmpty(code);
        return new Outcome<T>(OutcomeKind.Skipped, code, value: default!);
    }

    public static Outcome<T> Canceled(string? code = null)
    {
        code ??= DefaultCanceledCode;
        ArgumentException.ThrowIfNullOrEmpty(code);
        return new Outcome<T>(OutcomeKind.Canceled, code, value: default!);
    }

    private static void ThrowNoValue(OutcomeKind kind)
        => throw new InvalidOperationException($"Outcome has no value. Kind='{kind}'.");

    private static void ThrowUnsetAccess(string propertyName)
        => throw new InvalidOperationException($"Cannot access '{propertyName}' on an Unset outcome.");
}

