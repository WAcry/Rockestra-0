namespace Rockestra.Core;

public readonly struct ModuleSignature : IEquatable<ModuleSignature>
{
    private readonly Type _argsType;
    private readonly Type _inputType;
    private readonly Type _outputType;

    internal ModuleSignature(Type argsType, Type inputType, Type outputType)
    {
        ArgumentNullException.ThrowIfNull(argsType);
        ArgumentNullException.ThrowIfNull(inputType);
        ArgumentNullException.ThrowIfNull(outputType);

        _argsType = argsType;
        _inputType = inputType;
        _outputType = outputType;
    }

    public Type ArgsType => _argsType;

    public Type InputType => _inputType;

    public Type OutputType => _outputType;

    public bool Equals(ModuleSignature other)
        => _argsType == other._argsType && _inputType == other._inputType && _outputType == other._outputType;

    public override bool Equals(object? obj) => obj is ModuleSignature other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_argsType, _inputType, _outputType);

    public static bool operator ==(ModuleSignature left, ModuleSignature right) => left.Equals(right);

    public static bool operator !=(ModuleSignature left, ModuleSignature right) => !left.Equals(right);

    public override string ToString()
        => $"IModule<{_argsType.Name},{_inputType.Name},{_outputType.Name}>";
}

