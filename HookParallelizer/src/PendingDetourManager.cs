using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;

namespace HookParallelizer;

internal static class PendingDetourManager {
    private record PendingDetours(ConcurrentQueue<IPendingDetour> pending, DummyDetour dummy) {
        public PendingDetours(MethodBase method) : this(
            new ConcurrentQueue<IPendingDetour>(),
            new DummyDetour(method)
        ) { }
    }

    private static readonly ConcurrentBag<MethodBase> _havePendingAdditions = [ ];
    private static readonly ConcurrentDictionary<MethodBase, PendingDetours> _pendingAdditions = [ ];
    private static readonly ConcurrentDictionary<IDetour, byte> _pendingRemovals = [ ];

    private static readonly EventWaitHandle _notifyDetours = new(true, EventResetMode.AutoReset);

    static PendingDetourManager() {
        Log.Info("Starting hook collection");

        _ = new Hook(typeof(ILHook).GetMethod(nameof(ILHook.Dispose)), On_ILHook_Dispose);
        _ = new Hook(typeof(Hook).GetMethod(nameof(Hook.Dispose)), On_Hook_Dispose);

        // this will prevent the hooks from getting added and just add them to _pendingHooks instead
        // these should go IN THIS ORDER SPECIFICALLY. do NOT change the order.
        // also be careful with them, since they dont call orig, callers should not try to access anything in them
        // until HookParallelizer is disposed of
        _ = PendingILHook.HookCtor(On_ILHook_ctor);
        _ = PendingHook.HookCtor(On_Hook_ctor);

        int threadCount = Math.Max(Environment.ProcessorCount - 2, 1);
        Log.Info($"Starting {threadCount} hooking threads");
        for (int i = 0; i < threadCount; i++) {
            Thread thread = new(HookingThread) {
                Name = $"Hooking Thread {i + 1}"
            };
            thread.Start();
        }
    }

    private static void HookingThread() {
        try {
            while (true) {
                if (_havePendingAdditions.TryTake(out MethodBase method)) {
                    if (!Monitor.TryEnter(method))
                        continue;
                    try {
                        ApplyFor(method);
                    }
                    finally {
                        Monitor.Exit(method);
                    }

                    continue;
                }

                _notifyDetours.WaitOne();
            }
        }
        catch (ThreadAbortException) {
            Log.Info("Stopping");
        }
        catch (Exception ex) {
            Log.Error(ex);
            throw;
        }
        // ReSharper disable once FunctionNeverReturns
    }

    public static void ApplyFor(MethodBase method) {
        Log.Debug($"applying pending detours for {method.GetID()}");
        using Log.DebugNest nest = new();

        PendingDetours detours = _pendingAdditions[method];

        // force jit before applying any hooks, will add dummy detour if not already added
        method.GetNativeStart();

        while (detours.pending.TryDequeue(out IPendingDetour detour)) {
            lock (detour.detour) {
                if (_pendingRemovals.TryRemove(detour.detour, out _)) {
                    Log.Debug("skipping removed detour");
                    continue;
                }
                detour.InvokeCtor();
            }
        }
    }

    private static void On_ILHook_ctor(
        ILHook self,
        MethodBase from,
        ILContext.Manipulator manipulator,
        ref ILHookConfig config
    ) {
        Log.Debug($"adding il hook from {from.GetID()} to {manipulator.Method.GetID()}");
        using Log.DebugNest _ = new();
        AddPendingDetour(new PendingILHook(self, from, manipulator, config));
    }

    private static void On_ILHook_Dispose(Action<ILHook> orig, ILHook self) {
        lock (self) {
            if (self.Method is not null) {
                Log.Debug($"removing il hook to {self.Manipulator.Method.GetID()} from {self.Method.GetID()}");
                using Log.DebugNest _ = new();
                orig(self);
            }
            else {
                Log.Debug("removing il hook");
                using Log.DebugNest _ = new();
                Log.Debug("adding pending removal");
                _pendingRemovals.TryAdd(self, 0);
            }
        }
    }

    private static void On_Hook_ctor(Hook self, MethodBase from, MethodInfo to, object target, ref HookConfig config) {
        Log.Debug($"adding hook from {from.GetID()} to {to.GetID()}");
        using Log.DebugNest _ = new();
        AddPendingDetour(new PendingHook(self, from, to, target, config));
    }

    private static void On_Hook_Dispose(Action<Hook> orig, Hook self) {
        lock (self) {
            if (self.Method is not null) {
                Log.Debug($"removing hook to {self.Target.GetID()} from {self.Method.GetID()}");
                using Log.DebugNest _ = new();
                orig(self);
            }
            else {
                Log.Debug("removing hook");
                using Log.DebugNest _ = new();
                Log.Debug("adding pending removal");
                _pendingRemovals.TryAdd(self, 0);
            }
        }
    }

    private static void AddPendingDetour(IPendingDetour detour) {
        Log.Debug($"adding pending detour to {detour.method.GetID()}");
        using Log.DebugNest _ = new();
        PendingDetours detours = _pendingAdditions.GetOrAdd(detour.method, method => new PendingDetours(method));
        detours.dummy.TryAddAuto();
        detours.pending.Enqueue(detour);
        _havePendingAdditions.Add(detour.method);
        _notifyDetours.Set();
    }
}
