using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using MonoMod.RuntimeDetour;
using MonoMod.RuntimeDetour.Platforms;
using MonoMod.Utils;
using MethodImplAttributes = System.Reflection.MethodImplAttributes;

namespace HookParallelizer;

internal partial class DummyDetour : IDisposable {
    private delegate void RuntimeMethodHandleCtor(ref RuntimeMethodHandle self, nint value);

    private static readonly RuntimeMethodHandleCtor _methodHandleCtor = AccessTools
        .Constructor(typeof(RuntimeMethodHandle), [ typeof(nint) ])
        .CreateDelegate<RuntimeMethodHandleCtor>();

    [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint mono_profiler_create(nint prof);

    [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mono_profiler_set_jit_done_callback(nint handle, MonoProfilerJitDoneCallback? cb);

    private delegate void MonoProfilerJitDoneCallback(nint prof, nint method, nint ji);

    private static readonly ConcurrentDictionary<MethodBase, DummyDetour> _added = [ ];
    private static readonly ConcurrentDictionary<nint, DummyDetour> _pending = [ ];

    private readonly MethodBase _sourceMethod;
    private nint _targetAddress;
    private NativeDetour? _detour;

    static DummyDetour() {
        RuntimeHelpers.RunClassConstructor(typeof(Template).TypeHandle);
        _ = new Hook(AccessTools.Method(typeof(Detour), nameof(Detour._TopUndo)), On_Detour_TopUndo);
        _ = new Hook(AccessTools.Method(typeof(Detour), nameof(Detour._TopApply)), On_Detour_TopApply);

        Log.Debug("adding jit_done callback");
        mono_profiler_set_jit_done_callback(mono_profiler_create(0), OnJitDone);
    }

    [ThreadStatic] private static bool _shouldSkipJitCallback;
    private static void OnJitDone(nint prof, nint method, nint ji) {
        if (_shouldSkipJitCallback)
            return;
        _shouldSkipJitCallback = true;
        if (_pending.TryRemove(method, out DummyDetour instance)) {
            Log.Debug($"jitted method for pending dummy detour {instance}");
            using Log.DebugNest _ = new();
            lock (instance._sourceMethod) {
                instance.Add();
            }
        }
        _shouldSkipJitCallback = false;
    }

    private static void On_Detour_TopUndo(Action<Detour> orig, Detour self) {
        if (!_added.TryGetValue(self.Method, out DummyDetour instance)) {
            orig(self);
            return;
        }
        instance.TopUndo(self);
    }

    private static void On_Detour_TopApply(Action<Detour> orig, Detour self) {
        if (!_added.TryGetValue(self.Method, out DummyDetour instance)) {
            orig(self);
            return;
        }
        instance.TopApply(self);
    }

    public DummyDetour(MethodBase method) {
        _sourceMethod = method.Pin();

        Log.Debug($"creating dummy detour {this}");
        using Log.DebugNest _ = new();

        if (TryGetNativeStart(method) == 0) {
            AddPending();
        }
        else {
            Add();
        }
    }

    private void AddPending() {
        Log.Debug($"adding pending dummy detour {this}");
        using Log.DebugNest _ = new();
        if (_pending.TryGetValue(_sourceMethod.MethodHandle.Value, out DummyDetour existing)) {
            Log.Warn("old dummy detour was not removed before adding new pending one");
            using (new Log.DebugNest())
                Log.Debug(existing);
            existing.Done();
        }
        _pending[_sourceMethod.MethodHandle.Value] = this;
    }

    public void RemovePending() {
        Log.Debug($"removing pending dummy detour {this}");
        using Log.DebugNest nest = new();
        if (!_pending.TryRemove(_sourceMethod.MethodHandle.Value, out _))
            Log.Debug("was not pending");
    }

    private void Add() {
        Log.Debug($"adding dummy detour {this}");
        using Log.DebugNest nest = new();

        (nint sourceAddress, _targetAddress) = Template.InstantiateFor(_sourceMethod);

        if (TryFindTopDetour(_sourceMethod, out Detour? topDetour)) {
            Log.Debug("reusing existing native detour");
            _detour = topDetour._TopDetour;
            TopUndo(topDetour);
        }
        else {
            _detour = new NativeDetour(sourceAddress, _targetAddress);
        }

        if (_added.TryGetValue(_sourceMethod, out DummyDetour existing)) {
            Log.Warn("old dummy detour was not removed before adding new one");
            using (new Log.DebugNest())
                Log.Debug(existing);
            existing.Done();
        }
        _added[_sourceMethod] = this;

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
        Log.Debug($"dummy detour done {this}");
        using Log.DebugNest nest = new();

        if (!TryFindTopDetour(_sourceMethod, out Detour? _)) {
            // if there's no top detour for our source method
            // that means the native detour is owned by us and we should dispose it
            Log.Debug("no detours for source method, disposing native detour");
            _detour?.Dispose();
        }

        _detour = null;
        _added.TryRemove(_sourceMethod, out _);
        _pending.TryRemove(_sourceMethod.MethodHandle.Value, out _);
    }

    public void Dispose() {
        Log.Debug($"disposing dummy detour {this}");
        using Log.DebugNest nest = new();

        Done();

        _sourceMethod.Unpin();

        if (_targetAddress != 0)
            DetourHelper.Native.MemFree(_targetAddress);
    }

    public override string ToString() =>
        $"@ {GetPinnedMethodHandle(_sourceMethod).Value.ToString("x")} ; {_sourceMethod.GetID()}";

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
            detour = detours.FindLast(x => x.IsTop);
            if (detour is null) {
                topDetour = null;
                return false;
            }
        }

        topDetour = detour;
        return true;
    }

    private static nint TryGetNativeStart(MethodBase method) {
        nint res;
        unsafe {
            short* iFlags = (short*)(method.MethodHandle.Value + 2);
            short savedIFlags = *iFlags;
            // set this on purpose so that the compile_special call somewhere inside GetFunctionPointer throws
            // without actually compiling the method
            // if its already compiled, it wont get far enough for this value being incorrect to matter
            // and will just return the compiled function pointer
            // basically, these are the two paths:
            // 1. GetFunctionPointer > ... > mono_jit_compile_method_with_opt
            //      > lookup_method (succeeds) > return
            // 2. GetFunctionPointer > ... > mono_jit_compile_method_with_opt
            //      > lookup_method (fails), compile_special (fails due to incorrect flag) > throw
            // see: https://github.com/Unity-Technologies/mono/blob/4b21e5d/mono/mini/mini-runtime.c#L2530
            //      https://github.com/Unity-Technologies/mono/blob/4b21e5d/mono/mini/mini-runtime.c#L2377
            // TODO: handle the wrapper_type == MONO_WRAPPER_OTHER case in compile_special
            *iFlags |= (short)MethodImplAttributes.Runtime;
            try {
                res = method.GetNativeStart();
            }
            catch (Exception) {
                res = 0;
            }
            *iFlags = savedIFlags;
        }
        return res;
    }
}
