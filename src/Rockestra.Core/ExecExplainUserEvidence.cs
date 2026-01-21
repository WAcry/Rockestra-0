namespace Rockestra.Core;

internal enum ExecExplainUserEvidenceValueKind : byte
{
    Null = 0,
    String = 1,
    Int64 = 2,
    Double = 3,
    Boolean = 4,
}

internal readonly struct ExecExplainUserEvidenceValue
{
    private readonly ExecExplainUserEvidenceValueKind _kind;
    private readonly long _int64;
    private readonly double _double;
    private readonly string? _string;

    private ExecExplainUserEvidenceValue(ExecExplainUserEvidenceValueKind kind, long int64, double @double, string? @string)
    {
        _kind = kind;
        _int64 = int64;
        _double = @double;
        _string = @string;
    }

    public ExecExplainUserEvidenceValueKind Kind => _kind;

    public string String => _string ?? string.Empty;

    public long Int64 => _int64;

    public double Double => _double;

    public bool Boolean => _int64 != 0;

    public static ExecExplainUserEvidenceValue FromString(string? value)
        => string.IsNullOrEmpty(value) ? default : new ExecExplainUserEvidenceValue(ExecExplainUserEvidenceValueKind.String, int64: 0, @double: 0, @string: value);

    public static ExecExplainUserEvidenceValue FromInt64(long value)
        => new(ExecExplainUserEvidenceValueKind.Int64, int64: value, @double: 0, @string: null);

    public static ExecExplainUserEvidenceValue FromDouble(double value)
        => new(ExecExplainUserEvidenceValueKind.Double, int64: 0, @double: value, @string: null);

    public static ExecExplainUserEvidenceValue FromBoolean(bool value)
        => new(ExecExplainUserEvidenceValueKind.Boolean, int64: value ? 1 : 0, @double: 0, @string: null);
}

internal readonly record struct ExecExplainUserEvidenceEntry(string Key, ExecExplainUserEvidenceValue Value);

