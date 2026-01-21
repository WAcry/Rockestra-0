namespace Rockestra.Core;

public enum ExecExplainRedactionMode : byte
{
    Sha256 = 0,
    None = 1,
    Redacted = 2,
}

public readonly struct ExecExplainRedactionPolicy
{
    private readonly ExecExplainRedactionMode _mode;

    public ExecExplainRedactionPolicy(ExecExplainRedactionMode mode)
    {
        if (mode != ExecExplainRedactionMode.Sha256 &&
            mode != ExecExplainRedactionMode.None &&
            mode != ExecExplainRedactionMode.Redacted)
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Redaction mode must be a defined value.");
        }

        _mode = mode;
    }

    public ExecExplainRedactionMode Mode => _mode;

    public static ExecExplainRedactionPolicy Default => new(ExecExplainRedactionMode.Sha256);

    public static ExecExplainRedactionPolicy UnsafeNone => new(ExecExplainRedactionMode.None);

    public static ExecExplainRedactionPolicy Redacted => new(ExecExplainRedactionMode.Redacted);
}

