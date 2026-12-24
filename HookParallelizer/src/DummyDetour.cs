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

    private static readonly ConcurrentDictionary<nint, DummyDetour> _pending = [ ];
    private static readonly ConcurrentDictionary<MethodBase, DummyDetour> _added = [ ];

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
            instance.SourceJitted();
        }
        _shouldSkipJitCallback = false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DummyDetourImpl(ulong methodHandleValue) {
        Log.Debug($"called method with pending hooks: dummy ptr {methodHandleValue:x}");
        using Log.DebugNest _ = new();

        RuntimeMethodHandle handle = new();
        _methodHandleCtor(ref handle, (nint)methodHandleValue);
        MethodBase method = ((DetourRuntimeMonoPlatform)DetourHelper.Runtime).GetPin(handle).Method;
        Log.Debug($"{method.GetID()}");

        DummyDetour dummy = _added[method];
        Log.Debug(dummy);

        dummy.SourceCalled();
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

    private readonly MethodBase _sourceMethod;
    private nint _targetAddress;
    private NativeDetour? _detour;
    private nint _pendingTarget;

    private readonly ConcurrentQueue<IPendingDetour> _pendingDetours = [ ];
    private static readonly ConcurrentDictionary<IDetour, byte> _pendingRemovals = [ ];

    private bool isPending {
        get {
#if DEBUG
            if (!_pending.TryGetValue(_sourceMethod.MethodHandle.Value, out DummyDetour existing))
                return false;
            if (existing != this)
                Log.Error($"pending existing {existing} != this {this}");
            return true;
#else
            return _pending.ContainsKey(_sourceMethod.MethodHandle.Value);
#endif
        }
    }

    private bool isAdded {
        get {
#if DEBUG
            if (!_added.TryGetValue(_sourceMethod, out DummyDetour existing))
                return false;
            if (existing != this)
                Log.Error($"added existing {existing} != this {this}");
            return true;
#else
            return _added.ContainsKey(_sourceMethod);
#endif
        }
    }

    // ReSharper disable once ConvertToPrimaryConstructor
    public DummyDetour(MethodBase method) => _sourceMethod = method;

    private void SourceJitted() {
        Log.Debug($"jitted method for pending dummy detour {this}");
        using Log.DebugNest _ = new();

        // removed from pending by caller

#if DEBUG
        // should be impossible because if a method isnt jitted it cant be added, and it *just* got jitted
        if (isAdded)
            return;
#endif

        Add(_sourceMethod.GetNativeStart());
    }

    private void Add(nint sourceAddress) {
        Log.Debug($"adding dummy detour {this}");
        using Log.DebugNest nest = new();

        _sourceMethod.Pin();
        _added[_sourceMethod] = this;

        if (_targetAddress == 0)
            _targetAddress = Template.InstantiateFor(_sourceMethod);

        if (TryFindTopDetour(_sourceMethod, out Detour? topDetour)) {
            Log.Debug("reusing existing native detour");
            _detour = topDetour._TopDetour;
            TopUndo(topDetour);
            _detour.ChangeTarget(_targetAddress);
        }
        else {
            _detour = new NativeDetour(sourceAddress, _targetAddress);
            _pendingTarget = _targetAddress;
        }

        Log.Debug($"{sourceAddress.ToString("x")} > {_targetAddress.ToString("x")}");
    }

    private void TopUndo(Detour detour) {
        if (!detour.IsTop)
            return;

#if DEBUG
        if (detour._TopDetour != _detour) {
            Log.Error("top detour is not our detour??");
        }
#endif

        _pendingTarget = _targetAddress;

        detour._TopDetour = null;
        detour.Method.Unpin();
        detour.TargetReal.Unpin();
    }

    private void TopApply(Detour detour) {
        if (detour.IsTop)
            return;

        _pendingTarget = detour.TargetReal.GetNativeStart();

        detour._TopDetour = _detour;
        detour.Method.Pin();
        detour.TargetReal.Pin();
    }

    private void SourceCalled() {
        lock (_sourceMethod) {
            ApplyPendingDetours();
            Done();
        }
    }

    public void AddPendingDetour(IPendingDetour detour) {
        if (!isPending && !isAdded) {
            if (!TryGetNativeStart(_sourceMethod, out nint sourceAddress)) {
                Log.Debug($"adding pending dummy detour {this}");
                _pending[_sourceMethod.MethodHandle.Value] = this;
            }
            else {
                Add(sourceAddress);
            }
        }
        _pendingDetours.Enqueue(detour);
    }

    public static void RemoveDetour(IDetour detour) {
        Log.Debug("adding pending removal");
        lock (detour) {
            _pendingRemovals.TryAdd(detour, 0);
        }
    }

    public void ApplyPendingDetours() {
        Log.Debug($"applying pending detours for {_sourceMethod.GetID()}");
        using Log.DebugNest nest = new();

        // force jit before applying any hooks, will add dummy detour if not already added
        _sourceMethod.GetNativeStart();

        while (_pendingDetours.TryDequeue(out IPendingDetour detour)) {
            lock (detour.detour) {
                if (_pendingRemovals.TryRemove(detour.detour, out _)) {
                    Log.Debug("skipping removed detour");
                    continue;
                }
                detour.InvokeCtor();
            }
        }
    }

    private void Done() {
        Log.Debug($"dummy detour done {this}");
        using Log.DebugNest nest = new();

        if (_pendingTarget == _targetAddress) {
            Log.Debug("no detours for source method, disposing native detour");
            _detour?.Dispose();
        }
        else if (_pendingTarget != 0) {
            Log.Debug($"changing target to {_pendingTarget.ToString("x")}");
            _detour?.ChangeTarget(_pendingTarget);
        }
        else {
            Log.Debug("not changing target");
        }

        _detour = null;
        _pendingTarget = 0;
        _pending.TryRemove(_sourceMethod.MethodHandle.Value, out _);
        if (_added.TryRemove(_sourceMethod, out _))
            _sourceMethod.Unpin();
    }

    // should never be disposed, dummy detours stay allocated forever
    public void Dispose() {
        Log.Debug($"disposing dummy detour {this}");
        using Log.DebugNest nest = new();

        Done();

        if (_targetAddress != 0)
            DetourHelper.Native.MemFree(_targetAddress);
    }

    public override string ToString() =>
        $"@ {GetPinnedMethodHandle(_sourceMethod).Value.ToString("x")} ; {_sourceMethod.MethodHandle.Value.ToString("x")} ; {_sourceMethod.GetID()}";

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

    private static bool TryGetNativeStart(MethodBase method, out nint nativeStart) {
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
                nativeStart = method.GetNativeStart();
            }
            catch (Exception) {
                nativeStart = 0;
            }
            *iFlags = savedIFlags;
        }
        return nativeStart != 0;
    }
}
