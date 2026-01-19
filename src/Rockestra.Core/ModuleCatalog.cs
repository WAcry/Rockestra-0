using System.Collections.Frozen;
using System.Runtime.ExceptionServices;

namespace Rockestra.Core;

public sealed class ModuleCatalog
{
    private readonly FrozenDictionary<string, IModuleRegistration> _registrations;

    internal ModuleCatalog(FrozenDictionary<string, IModuleRegistration> registrations)
    {
        _registrations = registrations;
    }

    public bool Contains(string moduleTypeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
        return _registrations.ContainsKey(moduleTypeId);
    }

    public bool TryGetMetadata(string moduleTypeId, out ModuleMetadata metadata)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);

        if (!_registrations.TryGetValue(moduleTypeId, out var registration))
        {
            metadata = default;
            return false;
        }

        metadata = registration.Metadata;
        return true;
    }

    public bool TryGetSignature(string moduleTypeId, out ModuleSignature signature)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);

        if (!_registrations.TryGetValue(moduleTypeId, out var registration))
        {
            signature = default;
            return false;
        }

        signature = registration.SignatureTypes;
        return true;
    }

    public ModuleCatalogEntry<TArgs, TIn, TOut> Get<TArgs, TIn, TOut>(string moduleTypeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);

        if (!_registrations.TryGetValue(moduleTypeId, out var registration))
        {
            throw new KeyNotFoundException($"Module type id '{moduleTypeId}' is not registered.");
        }

        if (registration is ModuleRegistration<TArgs, TIn, TOut> typed)
        {
            return typed.Entry;
        }

        throw new InvalidOperationException(
            $"Module type id '{moduleTypeId}' is registered with a different signature. Actual='{registration.Signature}'.");
    }

    internal interface IModuleRegistration
    {
        ModuleMetadata Metadata { get; }
        string Signature { get; }
        ModuleSignature SignatureTypes { get; }
    }

    internal sealed class ModuleRegistration<TArgs, TIn, TOut> : IModuleRegistration
    {
        private readonly ModuleExecutor<TArgs, TIn, TOut> _executor;
        private readonly ModuleSignature _signatureTypes;

        public ModuleRegistration(ModuleMetadata metadata, ModuleExecutor<TArgs, TIn, TOut> executor)
        {
            Metadata = metadata;
            _executor = executor;
            Signature = $"IModule<{typeof(TArgs).Name},{typeof(TIn).Name},{typeof(TOut).Name}>";
            _signatureTypes = new ModuleSignature(typeof(TArgs), typeof(TIn), typeof(TOut));
        }

        public ModuleMetadata Metadata { get; }

        public string Signature { get; }

        public ModuleSignature SignatureTypes => _signatureTypes;

        public ModuleCatalogEntry<TArgs, TIn, TOut> Entry => new(Metadata, _executor);
    }
}

public sealed class ModuleCatalogBuilder
{
    private Dictionary<string, ModuleCatalog.IModuleRegistration>? _registrations = new(StringComparer.Ordinal);

    public ModuleCatalogBuilder AddSingleton<TModule, TArgs, TIn, TOut>(
        string moduleTypeId,
        string kind,
        ModuleSemantics semantics,
        TModule module)
        where TModule : notnull, IModule<TArgs, TIn, TOut>
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
        ArgumentNullException.ThrowIfNull(module);

        var metadata = new ModuleMetadata(kind, semantics, ModuleLifetime.Singleton);
        AddRegistration(moduleTypeId, new ModuleCatalog.ModuleRegistration<TArgs, TIn, TOut>(metadata, module.ExecuteAsync));
        return this;
    }

    public ModuleCatalogBuilder AddTransient<TModule, TArgs, TIn, TOut>(
        string moduleTypeId,
        string kind,
        ModuleSemantics semantics,
        Func<IServiceProvider, TModule> factory)
        where TModule : notnull, IModule<TArgs, TIn, TOut>
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleTypeId);
        ArgumentNullException.ThrowIfNull(factory);

        var metadata = new ModuleMetadata(kind, semantics, ModuleLifetime.Transient);
        AddRegistration(
            moduleTypeId,
            new ModuleCatalog.ModuleRegistration<TArgs, TIn, TOut>(
                metadata,
                ctx => ExecuteTransient<TModule, TArgs, TIn, TOut>(factory, ctx)));
        return this;
    }

    public ModuleCatalog Build()
    {
        var registrations = _registrations ?? throw new InvalidOperationException("This builder has already been built.");
        _registrations = null;
        return new ModuleCatalog(registrations.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private void AddRegistration(string moduleTypeId, ModuleCatalog.IModuleRegistration registration)
    {
        var registrations = _registrations ?? throw new InvalidOperationException("This builder has already been built.");

        if (!registrations.TryAdd(moduleTypeId, registration))
        {
            throw new InvalidOperationException($"Module type id '{moduleTypeId}' is already registered.");
        }
    }

    private static ValueTask<Outcome<TOut>> ExecuteTransient<TModule, TArgs, TIn, TOut>(
        Func<IServiceProvider, TModule> factory,
        ModuleContext<TArgs, TIn> ctx)
        where TModule : notnull, IModule<TArgs, TIn, TOut>
    {
        var module = factory(ctx.Services);
        try
        {
            var outcomeTask = module.ExecuteAsync(ctx);
            if (!outcomeTask.IsCompletedSuccessfully)
            {
                return AwaitOutcomeAndDisposeAsync(module, outcomeTask);
            }

            var outcome = outcomeTask.Result;
            var disposeTask = DisposeModuleAsync(module);
            if (!disposeTask.IsCompletedSuccessfully)
            {
                return AwaitDisposeAndReturnAsync(disposeTask, outcome);
            }

            return new ValueTask<Outcome<TOut>>(outcome);
        }
        catch (Exception ex)
        {
            var disposeTask = DisposeModuleAsync(module);
            if (!disposeTask.IsCompletedSuccessfully)
            {
                return AwaitDisposeAndRethrowAsync(disposeTask, ExceptionDispatchInfo.Capture(ex));
            }

            throw;
        }

        static async ValueTask<Outcome<TOut>> AwaitOutcomeAndDisposeAsync(TModule module, ValueTask<Outcome<TOut>> outcomeTask)
        {
            try
            {
                return await outcomeTask.ConfigureAwait(false);
            }
            finally
            {
                await DisposeModuleAsync(module).ConfigureAwait(false);
            }
        }

        static async ValueTask<Outcome<TOut>> AwaitDisposeAndReturnAsync(ValueTask disposeTask, Outcome<TOut> outcome)
        {
            await disposeTask.ConfigureAwait(false);
            return outcome;
        }

        static async ValueTask<Outcome<TOut>> AwaitDisposeAndRethrowAsync(ValueTask disposeTask, ExceptionDispatchInfo exceptionDispatchInfo)
        {
            await disposeTask.ConfigureAwait(false);
            exceptionDispatchInfo.Throw();
            return default;
        }

        static ValueTask DisposeModuleAsync(TModule module)
        {
            if (module is IAsyncDisposable asyncDisposable)
            {
                return asyncDisposable.DisposeAsync();
            }

            if (module is IDisposable disposable)
            {
                disposable.Dispose();
                return default;
            }

            return default;
        }
    }
}

public delegate ValueTask<Outcome<TOut>> ModuleExecutor<TArgs, TIn, TOut>(ModuleContext<TArgs, TIn> ctx);

public readonly struct ModuleCatalogEntry<TArgs, TIn, TOut>
{
    private readonly ModuleExecutor<TArgs, TIn, TOut> _executor;

    internal ModuleCatalogEntry(ModuleMetadata metadata, ModuleExecutor<TArgs, TIn, TOut> executor)
    {
        Metadata = metadata;
        _executor = executor;
    }

    public ModuleMetadata Metadata { get; }

    public ValueTask<Outcome<TOut>> ExecuteAsync(ModuleContext<TArgs, TIn> ctx) => _executor(ctx);
}
