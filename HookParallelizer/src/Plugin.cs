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
    private static Plugin _instance = null!;

    private static readonly Stack<IDetour> _tempHooks = [ ];

    private static readonly ConcurrentBag<MethodBase> _methodsWithDetours = [ ];
    private static readonly ConcurrentDictionary<MethodBase, (List<IPendingDetour> pending, DummyDetour dummy)> _methodDetours = [ ];
    private static readonly ConcurrentDictionary<IDetour, IPendingDetour> _detourToPendingDetour = [ ];
    private static readonly ConcurrentBag<DummyDetour> _deferredDummyDisposals = [ ];

    private static readonly EventWaitHandle _notifyWaitForHooks = new(true, EventResetMode.AutoReset);
    private static readonly EventWaitHandle _notifyDetours = new(true, EventResetMode.AutoReset);

    private Plugin() {
        _instance = this;

        Stopwatch stopwatch = new();

        DetourContext context = new() { After = [ "*" ] };
        using (context) {
            On.ProcessManager.InitSoundLoader += (orig, self) => {
                orig(self);
                LogInfo($"collecting took {stopwatch.Elapsed}");
                stopwatch.Restart();
                WaitForHooks();
                stopwatch.Stop();
                LogInfo($"waiting took {stopwatch.Elapsed}");
            };
        }

        stopwatch.Restart();

        StartCollection();

        int threadCount = Math.Max(Environment.ProcessorCount - 2, 1);
        LogInfo($"starting {threadCount} hook application threads");
        for (int i = 0; i < threadCount; i++) {
            Thread thread = new(HookApplicationThread) {
                Name = $"hook application thread {i}"
            };
            thread.Start();
        }
    }

    private static void WaitForHooks() {
        while (_methodDetours.Count > 0)
            _notifyWaitForHooks.WaitOne();
    }

    private static void HookApplicationThread() {
        while (true) {
            if (_methodsWithDetours.TryTake(out MethodBase method)) {
                ApplyPendingDetoursFor(method, false);
                continue;
            }

            _notifyWaitForHooks.Set();

            if (_deferredDummyDisposals.TryTake(out DummyDetour dummyDetour)) {
                dummyDetour.Dispose();
                continue;
            }

            _notifyDetours.WaitOne();
        }
    }

    private static void ApplyPendingDetoursFor(MethodBase target, bool deferDummyDisposal) {
        LogDebug($"applying pending detours for {target.GetID()}");
        lock (target) {
            if (!_methodDetours.TryRemove(target, out (List<IPendingDetour>, DummyDetour) detours))
                return;
            (List<IPendingDetour> pending, DummyDetour dummy) = detours;

            if (deferDummyDisposal) {
                _deferredDummyDisposals.Add(dummy);
            }
            else {
                dummy.Dispose();
            }

            foreach (IPendingDetour detour in pending)
                detour.InvokeCtor();
        }
    }

    private class DummyDetour : IDisposable {
        private const ulong Placeholder = 0x7ff_ba115_deadbeef; // balls, dead beef
        private const int MaxNativeDetourPatchLength = 14; // on x86

        private static readonly byte[] _template;
        private static readonly List<int> _templateSelfDetourOffsets = [ ];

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
            LogDebug($"orig dummy detour template: {templateStart.ToString("x")} + {templateSize:x}");

            // the ret instruction at the end will be replaced with a jump which takes more space
            // so increase the template size a bit
            // subtract 1 because one byte (the ret instruction) will be replaced
            _template = new byte[templateSize + MaxNativeDetourPatchLength - 1];
            Marshal.Copy(templateStart, _template, 0, templateSize);

            for (int i = 0; i <= templateSize - sizeof(ulong); i++) {
                unsafe {
                    fixed (byte* x = &_template[i]) {
                        if (*(ulong*)x == Placeholder)
                            _templateSelfDetourOffsets.Add(i);
                    }
                }
            }
            if (_templateSelfDetourOffsets.Count == 0) {
                LogError("couldnt find placeholder in dummy detour template!!! shit will break!!!!");
            }
            else {
                string offsets = string.Join(", ", _templateSelfDetourOffsets.Select(x => x.ToString("x")));
                LogDebug($"dummy detour placeholder offsets: {offsets}");
            }
        }

        // setting breakpoints inside here causes mono to freak out and crash. do not!
        private static void DummyDetourTemplate(ulong p0, ulong p1, ulong p2, ulong p3) {
            GCHandle selfDetourHandle = GCHandle.FromIntPtr((nint)Placeholder);
            // c-style cast generates too complicated asm
            NativeDetour selfDetour = (selfDetourHandle.Target as NativeDetour)!;
            selfDetourHandle.Free();

            MethodBase target = selfDetour.Method;

            LogInfo("called hooked method while hook parallelizer is active, applying some hooks early");
            LogInfo($"   {target.GetID()}");

            // undo dummy detour
            LogDebug("   undoing dummy detour");
            selfDetour.Dispose();

            ApplyPendingDetoursFor(target, true);

            LogDebug($"   register args: {p0:x8} {p1:x8} {p2:x8} {p3:x8}");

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
        private ulong _selfDetourHandle;

        public DummyDetour(MethodBase method) {
            //LogDebug($"creating dummy detour @ {method.GetID()}");

            _targetMethod = method.Pin();
            Apply();
        }

        private void Apply() {
            //LogDebug($"applying dummy detour @ {_targetMethod.GetID()}");

            nint target = _targetMethod.GetNativeStart();

            //if (method.GetID() == "System.Void RainWorld::OnModsInit()")
            //    Debugger.Break();

            _detour = DetourHelper.Native.MemAlloc((uint)_template.Length);
            Marshal.Copy(_template, 0, _detour, _template.Length);

            _selfDetour = new NativeDetour(
                _targetMethod, target, _detour, new NativeDetourConfig { SkipILCopy = true }
            );

            // replace ret with a jump back to target
            nint lastInstructionOffset = _detour + _template.Length - MaxNativeDetourPatchLength;
            NativeDetourData temp = DetourHelper.Native.Create(lastInstructionOffset, target);
            DetourHelper.Native.Apply(temp);

            // replace placeholder with pointer to self detour
            GCHandle selfDetourHandle = GCHandle.Alloc(_selfDetour);
            _selfDetourHandle = (ulong)GCHandle.ToIntPtr(selfDetourHandle);
            unsafe {
                foreach (int offset in _templateSelfDetourOffsets)
                    *(ulong*)(_detour + offset) = _selfDetourHandle;
            }

            DetourHelper.Native.MakeExecutable(_detour, (uint)_template.Length);
            DetourHelper.Native.FlushICache(temp);
            DetourHelper.Native.Free(temp);

            //LogDebug($"   {target.ToString("x")} > {_detour.ToString("x")} + {_template.Length:x}");
        }

        public void Dispose() {
            _targetMethod.Unpin();

            if (_detour != 0)
                DetourHelper.Native.MemFree(_detour);

            // if self detour isnt freed, assume its gchandle isnt freed either
            if (_selfDetour is not { IsValid: true })
                return;
            GCHandle selfDetourHandle = GCHandle.FromIntPtr((nint)_selfDetourHandle);
            if (selfDetourHandle.IsAllocated)
                selfDetourHandle.Free();
            _selfDetour.Dispose();
        }
    }

    private static void StartCollection() {
        LogDebug("starting hook collection");

        _tempHooks.Push(new Hook(typeof(ILHook).GetMethod("Dispose"), On_ILHook_Dispose));
        _tempHooks.Push(new Hook(typeof(Hook).GetMethod("Dispose"), On_Hook_Dispose));

        // this will prevent the hooks from getting added and just add them to _pendingHooks instead
        // these should go IN THIS ORDER SPECIFICALLY. do NOT change the order.
        // also be careful with them, since they dont call orig, callers should not try to access anything in them
        // until HookParallelizer is disposed of
        _tempHooks.Push(PendingILHook.HookCtor(On_ILHook_ctor));
        _tempHooks.Push(PendingHook.HookCtor(On_Hook_ctor));
    }

    private static void StopCollection() {
        LogDebug("stopping hook collection");
        while (_tempHooks.Count > 0)
            _tempHooks.Pop().Dispose();
    }

    private static void On_ILHook_ctor(
        ILHook self,
        MethodBase from,
        ILContext.Manipulator manipulator,
        ref ILHookConfig config
    ) {
        //LogDebug($"adding il hook from {from.GetID()} to {manipulator.Method.GetID()}");
        AddPendingDetour(new PendingILHook(self, from, manipulator, config));
    }

    private static void On_ILHook_Dispose(Action<ILHook> orig, ILHook self) {
        if (self.IsValid) {
            //LogDebug($"removing il hook from {self.Method.GetID()}");
            orig(self);
        }
        else {
            RemovePendingDetour(self);
        }
    }

    private static void On_Hook_ctor(Hook self, MethodBase from, MethodInfo to, object target, ref HookConfig config) {
        // TODO: why it no woke
        if (from.GetID() == "System.Void RainWorld::OnModsInit()") {
            new PendingHook(self, from, to, target, config).InvokeCtor();
            return;
        }
        //LogDebug($"adding hook from {from.GetID()} to {to.GetID()}");
        AddPendingDetour(new PendingHook(self, from, to, target, config));
    }

    private static void On_Hook_Dispose(Action<Hook> orig, Hook self) {
        if (self.Detour is not null) {
            //LogDebug($"removing hook from {self.Method.GetID()}");
            orig(self);
        }
        else {
            RemovePendingDetour(self);
        }
    }

    private static void AddPendingDetour(IPendingDetour detour) {
        //LogDebug($"adding pending detour to {detour.method.GetID()}");
        lock (detour.method) {
            _detourToPendingDetour[detour.detour] = detour;
            if (_methodDetours.TryGetValue(detour.method, out (List<IPendingDetour> pending, DummyDetour) detours)) {
                detours.pending.Add(detour);
            }
            else {
                _methodDetours[detour.method] = ([ detour ], new DummyDetour(detour.method));
                _methodsWithDetours.Add(detour.method);
                _notifyDetours.Set();
            }
        }
    }

    private static void RemovePendingDetour(IDetour detour) {
        if (!_detourToPendingDetour.TryRemove(detour, out IPendingDetour pending))
            return;
        //LogDebug($"removing pending detour from {pending.method.GetID()}");
        lock (pending.method) {
            (List<IPendingDetour> pending, DummyDetour dummy) detours = _methodDetours[pending.method];
            detours.pending.Remove(pending);
            if (detours.pending.Count != 0)
                return;
            _methodDetours.TryRemove(pending.method, out _);
            detours.dummy.Dispose();
        }
    }

    private interface IPendingDetour {
        public IDetour detour { get; }
        public MethodBase method { get; }

        public void InvokeCtor();
    }

    // ReSharper disable once CapturedPrimaryConstructorParameterIsMutable
    private class PendingHook(Hook hook, MethodBase from, MethodInfo to, object? target, HookConfig config)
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
            //LogDebug($"   invoking hook ctor to {to.GetID()}");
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
    private class PendingILHook(ILHook hook, MethodBase from, ILContext.Manipulator manipulator, ILHookConfig config)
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
            //LogDebug($"   invoking il hook ctor to {manipulator.Method.GetID()}");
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

    private static void LogError(object data) {
        _instance.Logger.LogError(data);
    }

    private static void LogWarning(object data) {
        _instance.Logger.LogWarning(data);
    }

    private static void LogInfo(object data) {
        _instance.Logger.LogInfo(data);
    }

    [Conditional("DEBUG")]
    private static void LogDebug(object data) {
        _instance.Logger.LogDebug(data);
    }
}
