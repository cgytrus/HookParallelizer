using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;
using HarmonyLib;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;

namespace HookParallelizer;

public sealed partial class Plugin : BaseUnityPlugin {
    private static readonly ConcurrentBag<MethodBase> _havePendingAdditions = [ ];
    private static readonly ConcurrentDictionary<MethodBase, (List<IPendingDetour> pending, DummyDetour dummy)> _pendingAdditions = [ ];
    private static readonly ConcurrentDictionary<IDetour, byte> _pendingRemovals = [ ];
    private static readonly ConcurrentBag<DummyDetour> _deferredDummyDisposals = [ ];

    private static readonly EventWaitHandle _notifyWaitForHooks = new(true, EventResetMode.AutoReset);
    private static readonly EventWaitHandle _notifyDetours = new(true, EventResetMode.AutoReset);

    private Plugin() {
        Log.source = Logger;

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
                Name = $"Hooking {i}"
            };
            thread.Start();
        }
    }

    private static void HookApplicationThread() {
        while (true) {
            if (_havePendingAdditions.TryTake(out MethodBase method)) {
                ApplyPendingDetoursFor(method);
                continue;
            }

            _notifyWaitForHooks.Set();

            if (_deferredDummyDisposals.TryTake(out DummyDetour dummyDetour)) {
                dummyDetour.Dispose();
                continue;
            }

            _notifyDetours.WaitOne();
        }
        // ReSharper disable once FunctionNeverReturns
    }

    private static void ApplyPendingDetoursFor(MethodBase target) {
        Log.Info($"applying pending detours for {target.GetID()}");
        using Log.Nest nest = new();
        lock (target) {
            if (!_pendingAdditions.TryRemove(target, out (List<IPendingDetour>, DummyDetour) detours))
                return;
            (List<IPendingDetour> pending, DummyDetour dummy) = detours;

            dummy.Undo();
            _deferredDummyDisposals.Add(dummy);

            foreach (IPendingDetour detour in pending) {
                lock (detour.detour) {
                    if (_pendingRemovals.TryRemove(detour.detour, out _)) {
                        Log.Debug("skipping removed detour");
                        continue;
                    }
                    detour.InvokeCtor();
                }
            }
        }
    }

    private class DummyDetour : IDisposable {
        private const ulong Placeholder = 0x7ff_ba115_deadbeef; // balls, dead beef
        private const int MaxNativeDetourPatchLength = 14; // on x86

        private static readonly byte[] _template;
        private static readonly List<int> _templatePlaceholderOffsets = [ ];

        [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
        private static extern nint mono_domain_get();

        [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
        private static extern nint mono_jit_info_table_find(nint domain, nint addr);

        [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
        private static extern int mono_jit_info_get_code_size(nint ji);

        static DummyDetour() {
            MethodBase template = AccessTools.Method(typeof(DummyDetour), nameof(DummyDetourTemplate));

#if DEBUG
            // recompile template for simpler code in debug
            using (DynamicMethodDefinition dmd = new(template)) {
                template = dmd.Generate();
            }
#endif

            nint templateStart = template.GetNativeStart();
            nint templateJitInfo = mono_jit_info_table_find(mono_domain_get(), templateStart);
            int templateSize = mono_jit_info_get_code_size(templateJitInfo);
            Log.Debug($"orig dummy detour template: {templateStart.ToString("x")} + {templateSize:x}");

            // the ret instruction at the end will be replaced with a jump which takes more space
            // so increase the template size a bit
            // subtract 1 because one byte (the ret instruction) will be replaced
            _template = new byte[templateSize + MaxNativeDetourPatchLength - 1];
            Marshal.Copy(templateStart, _template, 0, templateSize);

            for (int i = 0; i <= templateSize - sizeof(ulong); i++) {
                unsafe {
                    fixed (byte* x = &_template[i]) {
                        if (*(ulong*)x == Placeholder)
                            _templatePlaceholderOffsets.Add(i);
                    }
                }
            }
            if (_templatePlaceholderOffsets.Count == 0) {
                Log.Error("couldnt find placeholder in dummy detour template!!! shit will break!!!!");
            }
            else {
                Log.Debug($"dummy detour placeholder offsets: {string.Join(", ", _templatePlaceholderOffsets.Select(x => x.ToString("x")))}");
            }
        }

        // setting breakpoints inside here causes mono to freak out and crash. do not!
        private static void DummyDetourTemplate(ulong p0, ulong p1, ulong p2, ulong p3) {
            Log.Info($"called method with pending hooks: dummy ptr {Placeholder:x}");
            using Log.Nest _ = new();

            // c-style cast generates too complicated asm
            MethodBase target = (GCHandle.FromIntPtr((nint)Placeholder).Target as MethodBase)!;

            //Log.Info($"called method with pending hooks: {target.GetID()}");
            Log.Info($"{target.GetID()}");

            ApplyPendingDetoursFor(target);
// TODO: safe transfer NativeDetour
            Log.Debug($"register args: {p0:x8} {p1:x8} {p2:x8} {p3:x8}");

            // make sure the 4 parameters that are stored in registers get set in the registers
            // we do this by calling an empty method with 4 parameters
            DummyDetourPopArgs(p0, p1, p2, p3);
        }

        // ReSharper disable UnusedParameter.Local
        private static void DummyDetourPopArgs(ulong p0, ulong p1, ulong p2, ulong p3) { }
        // ReSharper restore UnusedParameter.Local

        private readonly MethodBase _targetMethod;
        private nint _detour;
        private NativeDetour? _selfDetour;
        private GCHandle _targetHandle;

        public DummyDetour(MethodBase method) {
            //Log.Debug($"creating dummy detour @ {method.GetID()}");
            using Log.Nest _ = new();

            _targetMethod = method.Pin();
            Apply();
        }

        private void Apply() {
            Log.Debug($"applying dummy detour @ {_targetMethod.GetID()}");
            using Log.Nest _ = new();

            nint target = _targetMethod.GetNativeStart();

            _detour = DetourHelper.Native.MemAlloc((uint)_template.Length);
            Marshal.Copy(_template, 0, _detour, _template.Length);

            _selfDetour = new NativeDetour(
                _targetMethod, target, _detour, new NativeDetourConfig { SkipILCopy = true }
            );

            // replace ret with a jump back to target
            nint lastInstructionOffset = _detour + _template.Length - MaxNativeDetourPatchLength;
            NativeDetourData temp = DetourHelper.Native.Create(lastInstructionOffset, target);
            DetourHelper.Native.Apply(temp);

            // replace placeholder with pointer to self method
            _targetHandle = GCHandle.Alloc(_targetMethod);
            unsafe {
                foreach (int offset in _templatePlaceholderOffsets)
                    *(ulong*)(_detour + offset) = (ulong)GCHandle.ToIntPtr(_targetHandle);
            }

            DetourHelper.Native.MakeExecutable(_detour, (uint)_template.Length);
            DetourHelper.Native.FlushICache(temp);
            DetourHelper.Native.Free(temp);

            //Log.Debug($"{target.ToString("x")} > {_detour.ToString("x")} + {_template.Length:x}");
        }

        public void Undo() {
            if (_selfDetour is not { IsValid: true })
                return;
            Log.Debug($"undoing dummy detour @ {_targetMethod.GetID()}");
            _selfDetour.Dispose();
            _selfDetour = null;
        }

        public void Dispose() {
            Log.Debug($"disposing dummy detour @ {_targetMethod.GetID()}");
            using Log.Nest _ = new();
            lock (_targetMethod) {
                Undo();

                _targetMethod.Unpin();
                _targetHandle.Free();

                if (_detour != 0)
                    DetourHelper.Native.MemFree(_detour);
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
        using Log.Nest _ = new();
        lock (detour.method) {
            //lock (detour.detour) {
            //    if (_pendingRemovals.TryRemove(detour.detour, out _)) {
            //        Log.Debug("removed pending removal");
            //        return;
            //    }
            //}
            if (_pendingAdditions.TryGetValue(detour.method, out (List<IPendingDetour> pending, DummyDetour) detours)) {
                detours.pending.Add(detour);
            }
            else {
                _pendingAdditions[detour.method] = ([ detour ], new DummyDetour(detour.method));
                _havePendingAdditions.Add(detour.method);
                _notifyDetours.Set();
            }
        }
    }
}
