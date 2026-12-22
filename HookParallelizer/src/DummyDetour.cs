using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MonoMod.RuntimeDetour;
using MonoMod.RuntimeDetour.Platforms;
using MonoMod.Utils;

namespace HookParallelizer;

internal partial class DummyDetour : IDisposable {
    private delegate void RuntimeMethodHandleCtor(ref RuntimeMethodHandle self, nint value);

    private static readonly RuntimeMethodHandleCtor _methodHandleCtor = AccessTools
        .Constructor(typeof(RuntimeMethodHandle), [ typeof(nint) ])
        .CreateDelegate<RuntimeMethodHandleCtor>();

    private static readonly ConcurrentDictionary<MethodBase, DummyDetour> _instances = [ ];

    private readonly MethodBase _sourceMethod;
    private readonly nint _targetAddress;
    private NativeDetour? _detour;

    static DummyDetour() {
        RuntimeHelpers.RunClassConstructor(typeof(Template).TypeHandle);
        _ = new Hook(AccessTools.Method(typeof(Detour), nameof(Detour._TopUndo)), On_Detour_TopUndo);
        _ = new Hook(AccessTools.Method(typeof(Detour), nameof(Detour._TopApply)), On_Detour_TopApply);
    }

    private static void On_Detour_TopUndo(Action<Detour> orig, Detour self) {
        if (!_instances.TryGetValue(self.Method, out DummyDetour instance)) {
            orig(self);
            return;
        }
        instance.TopUndo(self);
    }

    private static void On_Detour_TopApply(Action<Detour> orig, Detour self) {
        if (!_instances.TryGetValue(self.Method, out DummyDetour instance)) {
            orig(self);
            return;
        }
        instance.TopApply(self);
    }

    public DummyDetour(MethodBase method) {
        _sourceMethod = method.Pin();

        Log.Debug($"creating dummy detour @ {_sourceMethod.GetID()}");
        using Log.DebugNest _ = new();

        (nint sourceAddress, _targetAddress) = Template.InstantiateFor(method);

        if (TryFindTopDetour(_sourceMethod, out Detour? topDetour)) {
            Log.Debug("reusing existing native detour");
            _detour = topDetour._TopDetour;
            TopUndo(topDetour);
        }
        else {
            _detour = new NativeDetour(sourceAddress, _targetAddress);
        }

        if (_instances.TryGetValue(_sourceMethod, out DummyDetour existingManager)) {
            Log.Warn("old manager was not removed before creating new one");
            existingManager.Done();
        }
        _instances[_sourceMethod] = this;

        Log.Debug($"{sourceAddress.ToString("x")} > {_targetAddress.ToString("x")}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DummyDetourImpl(ulong methodHandleValue) {
        Log.Debug($"called method with pending hooks: dummy ptr {methodHandleValue:x}");
        using Log.DebugNest _ = new();

        RuntimeMethodHandle handle = new();
        _methodHandleCtor(ref handle, (nint)methodHandleValue);
        MethodBase method = ((DetourRuntimeMonoPlatform)DetourHelper.Runtime).GetPin(handle).Method;

        Log.Debug($"{method.GetID()}");

        PendingDetourManager.ApplyFor(method);
    }

    private void TopUndo(Detour detour) {
        if (detour._TopDetour != _detour) {
            Log.Error("top detour is not our detour??");
        }

        _detour!.ChangeTarget(_targetAddress);

        if (!detour.IsTop)
            return;

        detour._TopDetour = null;
        detour.Method.Unpin();
        detour.TargetReal.Unpin();
    }

    private void TopApply(Detour detour) {
        _detour!.ChangeTarget(detour.TargetReal.GetNativeStart());

        if (detour.IsTop)
            return;

        detour._TopDetour = _detour;
        detour.Method.Pin();
        detour.TargetReal.Pin();
    }

    public void Done() {
        Log.Debug($"dummy detour done {GetPinnedMethodHandle(_sourceMethod).Value.ToString("x")} @ {_sourceMethod.GetID()}");
        using Log.DebugNest nest = new();

        if (!TryFindTopDetour(_sourceMethod, out Detour? _)) {
            // if there's no top detour for our source method
            // that means the native detour is owned by us and we should dispose it
            Log.Debug("no detours for source method, disposing native detour");
            _detour?.Dispose();
        }

        _detour = null;
        _instances.TryRemove(_sourceMethod, out _);
    }

    public void Dispose() {
        Log.Debug($"disposing dummy detour {GetPinnedMethodHandle(_sourceMethod).Value.ToString("x")} @ {_sourceMethod.GetID()}");
        using Log.DebugNest nest = new();

        Done();

        _sourceMethod.Unpin();
        DetourHelper.Native.MemFree(_targetAddress);
    }

    private static RuntimeMethodHandle GetPinnedMethodHandle(MethodBase method) =>
        ((DetourRuntimeMonoPlatform)DetourHelper.Runtime).GetPin(method.GetIdentifiable()).Handle;

    private static bool TryFindTopDetour(MethodBase method, [NotNullWhen(true)] out Detour? topDetour) {
        List<Detour> detours;
        // this is not ConcurrentDictionary because for WHATEVER GOD AWFUL FUCKING REASON
        // rain world NOT ONLY bundles ancient monomod, which isnt a problem in this specific case just to be clear,
        // but it also bundles the build of monomod for .NET 3.5
        // im genuinely going to slime somebody
        lock (Detour._DetourMap) {
            if (!Detour._DetourMap.TryGetValue(method, out detours)) {
                topDetour = null;
                return false;
            }
        }

        Detour? detour;
        lock (detours) {
            detour = detours.FindLast(x => x.IsApplied);
            if (detour is null) {
                topDetour = null;
                return false;
            }
        }

        topDetour = detour;
        return true;
    }
}
