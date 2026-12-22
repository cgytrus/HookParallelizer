using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx;
using HarmonyLib;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.RuntimeDetour.Platforms;
using MonoMod.Utils;

namespace HookParallelizer;

public sealed partial class Plugin : BaseUnityPlugin {
    private static readonly ConcurrentBag<MethodBase> _havePendingAdditions = [ ];
    private static readonly ConcurrentDictionary<MethodBase, (List<IPendingDetour> pending, NativeDetourManager dummy)> _pendingAdditions = [ ];
    private static readonly ConcurrentDictionary<IDetour, byte> _pendingRemovals = [ ];
    private static readonly ConcurrentBag<NativeDetourManager> _deferredDummyDisposals = [ ];

    private static readonly EventWaitHandle _notifyWaitForHooks = new(true, EventResetMode.AutoReset);
    private static readonly EventWaitHandle _notifyDetours = new(true, EventResetMode.AutoReset);

    private static readonly ConcurrentDictionary<nint, uint> _stupid = [ ];

    public static void CheckWrite(nint start, uint size) {
        long end = start + size - 1;

        if (!_stupid.Keys.Select(x => (long)x).Any(x => x <= start)) {
            Log.Error("write after free!!!!!!!");
            Log.Error("allocated: none");
            Log.Error($"written: {start.ToString("x")}-{end:x}");
            Debugger.Break();
            return;
        }

        long allocatedStart = _stupid.Keys.Select(x => (long)x).Where(x => x <= start).Max();
        uint allocatedSize = _stupid[(nint)allocatedStart];
        long allocatedEnd = allocatedStart + allocatedSize - 1;

        if (end <= allocatedEnd)
            return;
        Log.Error("write after free!!!!!!!");
        Log.Error($"allocated: {allocatedStart:x}-{allocatedEnd:x}");
        Log.Error($"written: {start.ToString("x")}-{end:x}");
        Debugger.Break();
    }

    private delegate uint TryMemAllocScratchCloseTo(DetourRuntimeILPlatform self, IntPtr target, out IntPtr ptr, int size);
    private delegate void Write1(IntPtr to, ref int offs, byte value);
    private delegate void Write2(IntPtr to, ref int offs, ushort value);
    private delegate void Write4(IntPtr to, ref int offs, uint value);
    private delegate void Write8(IntPtr to, ref int offs, ulong value);

    private Plugin() {
        Log.Setup(Logger);

        //_ = new Hook(
        //    AccessTools.Method(typeof(DetourNativeX86Platform), nameof(DetourNativeX86Platform.MemAlloc)),
        //    On_MemAlloc
        //);
        //_ = new Hook(
        //    AccessTools.Method(typeof(DetourNativeX86Platform), nameof(DetourNativeX86Platform.MemFree)),
        //    On_MemFree
        //);
        //_ = new Hook(
        //    AccessTools.Method(typeof(DetourNativeX86Platform), nameof(DetourNativeX86Platform.Copy)),
        //    On_Copy
        //);
        //_ = new Hook(
        //    AccessTools.Method(typeof(DetourRuntimeILPlatform), nameof(DetourRuntimeILPlatform.TryMemAllocScratchCloseTo)),
        //    On_TryMemAllocScratchCloseTo
        //);
        //_ = new Hook(
        //    AccessTools.Method(typeof(DetourHelper), nameof(DetourHelper.Write), [ typeof(IntPtr), typeof(int).MakeByRefType(), typeof(byte) ]),
        //    On_DetourHelper_Write1
        //);
        //_ = new Hook(
        //    AccessTools.Method(typeof(DetourHelper), nameof(DetourHelper.Write), [ typeof(IntPtr), typeof(int).MakeByRefType(), typeof(ushort) ]),
        //    On_DetourHelper_Write2
        //);
        //_ = new Hook(
        //    AccessTools.Method(typeof(DetourHelper), nameof(DetourHelper.Write), [ typeof(IntPtr), typeof(int).MakeByRefType(), typeof(uint) ]),
        //    On_DetourHelper_Write4
        //);
        //_ = new Hook(
        //    AccessTools.Method(typeof(DetourHelper), nameof(DetourHelper.Write), [ typeof(IntPtr), typeof(int).MakeByRefType(), typeof(ulong) ]),
        //    On_DetourHelper_Write8
        //);

        RuntimeHelpers.RunClassConstructor(typeof(NativeDetourManager).TypeHandle);

        Log.Info("Starting hook collection");

        _ = new Hook(typeof(ILHook).GetMethod("Dispose"), On_ILHook_Dispose);
        _ = new Hook(typeof(Hook).GetMethod("Dispose"), On_Hook_Dispose);

        // this will prevent the hooks from getting added and just add them to _pendingHooks instead
        // these should go IN THIS ORDER SPECIFICALLY. do NOT change the order.
        // also be careful with them, since they dont call orig, callers should not try to access anything in them
        // until HookParallelizer is disposed of
        _ = PendingILHook.HookCtor(On_ILHook_ctor);
        _ = PendingHook.HookCtor(On_Hook_ctor);

        int threadCount = Math.Max(Environment.ProcessorCount - 2, 1);
        Log.Info($"Starting {threadCount} hooking threads");
        for (int i = 0; i < threadCount; i++) {
            Thread thread = new(HookApplicationThread) {
                Name = $"Hooking Thread {i + 1}"
            };
            thread.Start();
        }
        //Thread thread = new(() => {
        //    while (true) {
        //        if (_havePendingAdditions.TryTake(out MethodBase method)) {
        //            lock (method) {
        //                ApplyPendingDetoursFor(method);
        //            }
        //            continue;
        //        }

        //        _notifyDetours.WaitOne();
        //    }
        //}) {
        //    Name = "Hooking Thread"
        //};
        //thread.Start();

        //thread = new Thread(() => {
        //    while (true) {
        //        if (_deferredDummyDisposals.TryTake(out NativeDetourManager dummyDetour)) {
        //            dummyDetour.Dispose();
        //            continue;
        //        }

        //        _notifyDetours.WaitOne();
        //    }
        //}) {
        //    Name = "Disposing Thread"
        //};
        //thread.Start();
    }

    private static IntPtr On_MemAlloc(Func<DetourNativeX86Platform, uint, IntPtr> orig, DetourNativeX86Platform self, uint size) {
        IntPtr ptr = orig(self, size);
        _stupid.TryAdd(ptr, size);
        Log.Info($"alloc: {ptr.ToString("x")}-{(nint)ptr + size - 1:x}");
        return ptr;
    }

    private static void On_MemFree(Action<DetourNativeX86Platform, IntPtr> orig, DetourNativeX86Platform self, IntPtr ptr) {
        orig(self, ptr);
        _stupid.TryRemove(ptr, out uint size);
        Log.Info($"free: {ptr.ToString("x")}-{(nint)ptr + size - 1:x}");
    }

    private static void On_Copy(Action<DetourNativeX86Platform, IntPtr, IntPtr, byte> orig, DetourNativeX86Platform self, IntPtr src, IntPtr dst, byte type) {
        switch (type) {
            case 0:
                _stupid[src] = 5;
                CheckWrite(dst, 5);
                break;
            case 1:
            case 3:
                _stupid[src] = 6;
                CheckWrite(dst, 6);
                break;
            case 2:
                _stupid[src] = 14;
                CheckWrite(dst, 14);
                break;
        }
        orig(self, src, dst, type);
    }

    private static uint On_TryMemAllocScratchCloseTo(TryMemAllocScratchCloseTo orig, DetourRuntimeILPlatform self, IntPtr target, out IntPtr ptr, int size) {
        uint safeSize = orig(self, target, out ptr, size);
        if (ptr == (nint)0)
            return safeSize;
        _stupid.TryAdd(ptr, safeSize);
        Log.Info($"alloc scratch: {ptr.ToString("x")}-{(nint)ptr + safeSize - 1:x}");
        return safeSize;
    }

    private static void On_DetourHelper_Write8(Write8 orig, IntPtr to, ref int offs, ulong value) {
        CheckWrite(to + offs, sizeof(ulong));
        orig(to, ref offs, value);
    }

    private static void On_DetourHelper_Write4(Write4 orig, IntPtr to, ref int offs, uint value) {
        CheckWrite(to + offs, sizeof(uint));
        orig(to, ref offs, value);
    }

    private static void On_DetourHelper_Write2(Write2 orig, IntPtr to, ref int offs, ushort value) {
        CheckWrite(to + offs, sizeof(ushort));
        orig(to, ref offs, value);
    }

    private static void On_DetourHelper_Write1(Write1 orig, IntPtr to, ref int offs, byte value) {
        CheckWrite(to + offs, sizeof(byte));
        orig(to, ref offs, value);
    }

    private static void HookApplicationThread() {
        while (true) {
            if (_havePendingAdditions.TryTake(out MethodBase method)) {
                lock (method) {
                    ApplyPendingDetoursFor(method);
                }
                continue;
            }

            //_notifyWaitForHooks.Set();

            //if (_deferredDummyDisposals.TryTake(out NativeDetourManager dummyDetour)) {
            //    dummyDetour.Dispose();
            //    continue;
            //}

            //_notifyDetours.WaitOne();
        }
        // ReSharper disable once FunctionNeverReturns
    }

    internal static void ApplyPendingDetoursFor(MethodBase method) {
        if (!_pendingAdditions.TryRemove(method, out (List<IPendingDetour>, NativeDetourManager) detours))
            return;
        (List<IPendingDetour> pending, NativeDetourManager dummy) = detours;

        Log.Debug($"applying pending detours for {method.GetID()}");
        using Log.DebugNest nest = new();

        foreach (IPendingDetour detour in pending) {
            lock (detour.detour) {
                if (_pendingRemovals.TryRemove(detour.detour, out _)) {
                    Log.Debug("skipping removed detour");
                    continue;
                }
                detour.InvokeCtor();
            }
        }

        dummy.Done();
        _deferredDummyDisposals.Add(dummy);
    }

    internal static void WaitForPendingDetoursFor(MethodBase method) {
        Log.Info($"waiting for pending detours for {method.GetID()}");
        using Log.Nest nest = new();

        while (_pendingAdditions.ContainsKey(method)) {
            _notifyWaitForHooks.WaitOne();
        }

        lock (method) {
            Log.Debug("released lock");
        }
    }

    private static void On_ILHook_ctor(
        ILHook self,
        MethodBase from,
        ILContext.Manipulator manipulator,
        ref ILHookConfig config
    ) {
        Log.Debug($"adding il hook from {from.GetID()} to {manipulator.Method.GetID()}");
        using Log.Nest _ = new();
        AddPendingDetour(new PendingILHook(self, from, manipulator, config));
    }

    private static void On_ILHook_Dispose(Action<ILHook> orig, ILHook self) {
        lock (self) {
            if (self.Method is not null) {
                Log.Debug($"removing il hook from {self.Method.GetID()}");
                using Log.Nest _ = new();
                orig(self);
            }
            else {
                Log.Debug("removing hook");
                using Log.Nest _ = new();
                Log.Debug("adding pending removal");
                _pendingRemovals.TryAdd(self, 0);
            }
        }
    }

    private static void On_Hook_ctor(Hook self, MethodBase from, MethodInfo to, object target, ref HookConfig config) {
        Log.Debug($"adding hook from {from.GetID()} to {to.GetID()}");
        using Log.Nest _ = new();
        AddPendingDetour(new PendingHook(self, from, to, target, config));
    }

    private static void On_Hook_Dispose(Action<Hook> orig, Hook self) {
        lock (self) {
            if (self.Method is not null) {
                Log.Debug($"removing hook from {self.Method.GetID()}");
                using Log.Nest _ = new();
                orig(self);
            }
            else {
                Log.Debug("removing hook");
                using Log.Nest _ = new();
                Log.Debug("adding pending removal");
                _pendingRemovals.TryAdd(self, 0);
            }
        }
    }

    private static void AddPendingDetour(IPendingDetour detour) {
        Log.Debug($"adding pending detour to {detour.method.GetID()}");
        using Log.Nest nest = new();
        lock (detour.method) {
            lock (detour.detour) {
                if (_pendingRemovals.TryRemove(detour.detour, out _)) {
                    Log.Debug("removed pending removal");
                    return;
                }
            }
            if (_pendingAdditions.TryGetValue(detour.method, out (List<IPendingDetour> pending, NativeDetourManager) detours)) {
                detours.pending.Add(detour);
            }
            else {
                _pendingAdditions[detour.method] = ([ detour ], new NativeDetourManager(detour.method));
                _havePendingAdditions.Add(detour.method);
                _notifyDetours.Set();
            }
        }
    }
}
