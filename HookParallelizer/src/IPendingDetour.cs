using System;
using System.Reflection;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;

namespace HookParallelizer;

internal interface IPendingDetour {
    public IDetour detour { get; }
    public MethodBase method { get; }

    public void InvokeCtor();
}

// ReSharper disable once CapturedPrimaryConstructorParameterIsMutable
internal class PendingHook(Hook hook, MethodBase from, MethodInfo to, object? target, HookConfig config)
    : IPendingDetour {
    private delegate void Ctor(Hook self, MethodBase from, MethodInfo to, object? target, ref HookConfig config);

    private static readonly ConstructorInfo _ctorInfo =
        typeof(Hook).GetConstructor(
            [ typeof(MethodBase), typeof(MethodInfo), typeof(object), typeof(HookConfig).MakeByRefType() ]
        )!;

    private static readonly Ctor _ctor = _ctorInfo.CreateDelegate<Ctor>();

    private static Hook? _ctorHook;
    private static Ctor? _ctorTrampoline;

    public IDetour detour => hook;
    public MethodBase method => from;

    public void InvokeCtor() {
        Log.Debug($"invoking hook ctor to {to.GetID()}");
        using Log.DebugNest _ = new();
        Ctor ctor = _ctorHook is { IsValid: true, IsApplied: true } && _ctorTrampoline is not null
            ? _ctorTrampoline : _ctor;
        ctor(hook, from, to, target, ref config);
    }

    public static Hook HookCtor(Delegate detour) {
        if (_ctorHook is { IsValid: true, IsApplied: true })
            throw new InvalidOperationException();
        _ctorHook?.Dispose();
        _ctorHook = new Hook(_ctorInfo, detour);
        _ctorTrampoline = _ctorHook.GenerateTrampoline<Ctor>();
        return _ctorHook;
    }
}

// ReSharper disable once CapturedPrimaryConstructorParameterIsMutable
internal class PendingILHook(ILHook hook, MethodBase from, ILContext.Manipulator manipulator, ILHookConfig config)
    : IPendingDetour {
    private static readonly ConstructorInfo _ctorInfo =
        typeof(ILHook).GetConstructor(
            [ typeof(MethodBase), typeof(ILContext.Manipulator), typeof(ILHookConfig).MakeByRefType() ]
        )!;

    private delegate void Ctor(
        ILHook self, MethodBase from, ILContext.Manipulator manipulator, ref ILHookConfig config
    );

    private static readonly Ctor _ctor = _ctorInfo.CreateDelegate<Ctor>();

    private static Hook? _ctorHook;
    private static Ctor? _ctorTrampoline;

    public IDetour detour => hook;
    public MethodBase method => from;

    public void InvokeCtor() {
        Log.Debug($"invoking il hook ctor to {manipulator.Method.GetID()}");
        using Log.DebugNest _ = new();
        Ctor ctor = _ctorHook is { IsValid: true, IsApplied: true } && _ctorTrampoline is not null
            ? _ctorTrampoline : _ctor;
        ctor(hook, from, manipulator, ref config);
    }

    public static Hook HookCtor(Delegate detour) {
        if (_ctorHook is { IsValid: true, IsApplied: true })
            throw new InvalidOperationException();
        _ctorHook?.Dispose();
        _ctorHook = new Hook(_ctorInfo, detour);
        _ctorTrampoline = _ctorHook.GenerateTrampoline<Ctor>();
        return _ctorHook;
    }
}
