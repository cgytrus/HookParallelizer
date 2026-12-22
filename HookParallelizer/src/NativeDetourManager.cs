using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;

namespace HookParallelizer;

internal class NativeDetourManager : IDisposable {
    private const ulong Placeholder = 0x7ff_ba115_deadbeef; // balls, dead beef
    private const ulong Placeholder2 = 0x6ff_ba115_deadbeef; // balls, dead beef
    private const int MaxNativeDetourPatchLength = 14; // on x86

    private static readonly byte[] _template;
    private static readonly List<int> _templatePlaceholderOffsets = [ ];
    private static readonly List<int> _templatePlaceholder2Offsets = [ ];

    private static readonly AccessTools.FieldRef<Detour, NativeDetour?> _topDetourRef;
    private static readonly Dictionary<MethodBase, List<Detour>> _detourMap;
    private static readonly ConcurrentDictionary<nint, NativeDetourManager> _disposedManagers = [ ];

    private static readonly AccessTools.FieldRef<NativeDetour, NativeDetourData> _dataRef;
    private static readonly AccessTools.FieldRef<NativeDetour, nint> _backupNativeRef;

    private static readonly ConcurrentDictionary<MethodBase, NativeDetourManager> _managers = [ ];

    [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint mono_domain_get();

    [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint mono_jit_info_table_find(nint domain, nint addr);

    [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mono_jit_info_get_code_size(nint ji);

    static NativeDetourManager() {
        MethodBase template = AccessTools.Method(typeof(NativeDetourManager), nameof(DummyDetourTemplate));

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
        for (int i = 0; i <= templateSize - sizeof(ulong); i++) {
            unsafe {
                fixed (byte* x = &_template[i]) {
                    if (*(ulong*)x == Placeholder2)
                        _templatePlaceholder2Offsets.Add(i);
                }
            }
        }

        MethodBase popArgs = AccessTools.Method(typeof(NativeDetourManager), nameof(DummyDetourPopArgs));
        nint popArgsStart = popArgs.GetNativeStart();
        Log.Debug($"dummy detour pop args: {popArgsStart.ToString("x")}");

        _topDetourRef = AccessTools.FieldRefAccess<NativeDetour?>(typeof(Detour), "_TopDetour");
        _ = new Hook(AccessTools.Method(typeof(Detour), "_TopUndo"), On_Detour_TopUndo);
        _ = new Hook(AccessTools.Method(typeof(Detour), "_TopApply"), On_Detour_TopApply);

        _dataRef = AccessTools.FieldRefAccess<NativeDetourData>(typeof(NativeDetour), "_Data");
        _backupNativeRef = AccessTools.FieldRefAccess<nint>(typeof(NativeDetour), "_BackupNative");

        // this is not ConcurrentDictionary because for WHATEVER GOD AWFUL FUCKING REASON
        // rain world NOT ONLY bundles ancient monomod, which isnt a problem in this specific case just to be clear,
        // but it also bundles the build of monomod for .NET 3.5
        // im genuinely going to slime somebody
        _detourMap = (Dictionary<MethodBase, List<Detour>>)
            AccessTools.Field(typeof(Detour), "_DetourMap").GetValue(null);
    }

    // setting breakpoints inside here causes mono to freak out and crash. do not!
    private static void DummyDetourTemplate(ulong p0, ulong p1, ulong p2, ulong p3) {
        Log.Debug($"called method with pending hooks: {Placeholder2:x}  dummy ptr {Placeholder:x}");
        using (new Log.DebugNest()) {
            if (_disposedManagers.TryGetValue((nint)Placeholder2, out NativeDetourManager manager)) {
                Log.Error($"called disposed manager!!!! {Placeholder2:x}");
                Log.Debug(manager._sourceMethod.GetID());
                Log.Debug($"{manager._detour}");
                if (manager._detour is not null) {
                    Log.Debug($"IsValid = {manager._detour.IsValid}");
                    Log.Debug($"IsApplied = {manager._detour.IsApplied}");
                    Log.Debug($"Method = {manager._detour.Data.Method.ToString("x")}");
                    Log.Debug($"Target = {manager._detour.Data.Target.ToString("x")}");
                }
            }

            // c-style cast generates too complicated asm
            MethodBase method = (GCHandle.FromIntPtr((nint)Placeholder).Target as MethodBase)!;

            lock (method) {
                Log.Debug($"{method.GetID()}");

                Plugin.ApplyPendingDetoursFor(method);
                //Plugin.WaitForPendingDetoursFor(method);

                Log.Debug($"register args: {p0:x8} {p1:x8} {p2:x8} {p3:x8}");
            }
        }

        // make sure the 4 parameters that are stored in registers get set in the registers
        // we do this by calling an empty method with 4 parameters
        DummyDetourPopArgs(p0, p1, p2, p3);
    }

    // ReSharper disable UnusedParameter.Local
    private static void DummyDetourPopArgs(ulong p0, ulong p1, ulong p2, ulong p3) { }
    // ReSharper restore UnusedParameter.Local

    private static void On_Detour_TopUndo(Action<Detour> orig, Detour self) {
        if (!_managers.TryGetValue(self.Method, out NativeDetourManager manager)) {
            orig(self);
            return;
        }
        manager.TopUndo(self, ref _topDetourRef(self));
    }

    private static void On_Detour_TopApply(Action<Detour> orig, Detour self) {
        if (!_managers.TryGetValue(self.Method, out NativeDetourManager manager)) {
            orig(self);
            return;
        }
        manager.TopApply(self, ref _topDetourRef(self));
    }

    private static bool TryFindTopDetour(MethodBase method, [NotNullWhen(true)] out Detour? topDetour) {
        List<Detour> detours;
        lock (_detourMap) {
            if (!_detourMap.TryGetValue(method, out detours)) {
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

    private readonly MethodBase _sourceMethod;
    private readonly nint _targetAddress;
    private GCHandle _sourceHandle;

    private NativeDetour? _detour;

    public NativeDetourManager(MethodBase method) {
        _sourceMethod = method.Pin();

        Log.Debug($"creating dummy detour @ {_sourceMethod.GetID()}");
        using Log.Nest _ = new();

        nint sourceAddress = _sourceMethod.GetNativeStart();

        _targetAddress = DetourHelper.Native.MemAlloc((uint)_template.Length);
        Marshal.Copy(_template, 0, _targetAddress, _template.Length);

        // replace ret with a jump back to target
        nint lastInstructionOffset = _targetAddress + _template.Length - MaxNativeDetourPatchLength;
        NativeDetourData temp = DetourHelper.Native.Create(lastInstructionOffset, sourceAddress);
        DetourHelper.Native.Apply(temp);

        // replace placeholder with pointer to self method
        _sourceHandle = GCHandle.Alloc(_sourceMethod);
        Log.Debug(GCHandle.ToIntPtr(_sourceHandle).ToString("x"));
        unsafe {
            foreach (int offset in _templatePlaceholderOffsets) {
                Plugin.CheckWrite(_targetAddress + offset, sizeof(ulong));
                *(ulong*)(_targetAddress + offset) = (ulong)GCHandle.ToIntPtr(_sourceHandle);
            }
            foreach (int offset in _templatePlaceholder2Offsets) {
                Plugin.CheckWrite(_targetAddress + offset, sizeof(ulong));
                *(ulong*)(_targetAddress + offset) = (ulong)_targetAddress;
            }
        }

        DetourHelper.Native.MakeExecutable(_targetAddress, (uint)_template.Length);
        DetourHelper.Native.FlushICache(temp);
        DetourHelper.Native.Free(temp);

        if (TryFindTopDetour(_sourceMethod, out Detour? topDetour)) {
            Log.Debug("reusing existing native detour");
            _detour = _topDetourRef(topDetour)!;
            TopUndo(topDetour, ref _topDetourRef(topDetour));
        }
        else {
            _detour = new NativeDetour(sourceAddress, _targetAddress);
        }

        if (_managers.TryGetValue(_sourceMethod, out NativeDetourManager existingManager)) {
            Log.Warn("old manager was not removed before creating new one");
            existingManager.Done();
        }
        _managers[_sourceMethod] = this;

        Log.Debug($"{sourceAddress.ToString("x")} > {_targetAddress.ToString("x")} + {_template.Length:x}");
    }

    private void TopUndo(Detour detour, ref NativeDetour? topDetour) {
        if (topDetour != _detour) {
            Log.Error("top detour is not our detour??");
        }

        ChangeNativeDetourTarget(_detour!, _targetAddress);

        if (topDetour == null)
            return;

        topDetour = null;
        detour.Method.Unpin();
        detour.TargetReal.Unpin();
    }

    private void TopApply(Detour detour, ref NativeDetour? topDetour) {
        ChangeNativeDetourTarget(_detour!, detour.TargetReal.GetNativeStart());

        if (topDetour != null)
            return;

        topDetour = _detour;
        detour.Method.Pin();
        detour.TargetReal.Pin();
    }

    // HELLO EVERYONE
    // AND WELCOME TO ANOTHER EPISODE OF...
    // O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O
    // |                                                   |
    // O           ANCIENT UNTESTED MONOMOD CODE           O
    // |              THAT ISNT USED BY ANYONE             |
    // O              BLOWING UP IN YOUR FACE              O
    // |              WHEN YOU WANT TO USE IT              |
    // O                   with config                     O
    // |                                                   |
    // O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O-O
    private void ChangeNativeDetourTarget(NativeDetour detour, nint newTarget) {
        if (!detour.IsValid)
            throw new ObjectDisposedException(nameof(NativeDetour));

        ref nint backupNative = ref _backupNativeRef(detour);
        ref NativeDetourData data = ref _dataRef(detour);

        NativeDetourData oldData = data;
        data = DetourHelper.Native.Create(data.Method, newTarget);

        if (data.Size != oldData.Size) {
            DetourHelper.Native.Copy(backupNative, oldData.Method, oldData.Type);
            DetourHelper.Native.MemFree(backupNative);
            backupNative = DetourHelper.Native.MemAlloc(data.Size);
            DetourHelper.Native.Copy(data.Method, backupNative, data.Type);
        }

        DetourHelper.Native.MakeWritable(data);
        DetourHelper.Native.Apply(data);
        DetourHelper.Native.MakeExecutable(data);
        DetourHelper.Native.FlushICache(data);

        DetourHelper.Native.Free(oldData);
    }

    public void Done() {
        Log.Debug($"dummy detour done {GCHandle.ToIntPtr(_sourceHandle).ToString("x")} @ {_sourceMethod.GetID()}");
        using Log.Nest nest = new();

        if (!TryFindTopDetour(_sourceMethod, out Detour? _)) {
            // if there's no top detour for our source method
            // that means the native detour is owned by us and we should dispose it
            Log.Debug("no detours for source method, disposing native detour");
            _detour?.Dispose();
        }

        _detour = null;
        _managers.TryRemove(_sourceMethod, out _);
    }

    public void Dispose() {
        Log.Debug($"disposing dummy detour {GCHandle.ToIntPtr(_sourceHandle).ToString("x")} @ {_sourceMethod.GetID()}");
        using Log.Nest nest = new();

        Done();

        _disposedManagers.TryAdd(_targetAddress, this);
        //_sourceMethod.Unpin();
        //_sourceHandle.Free();
        //DetourHelper.Native.MemFree(_targetAddress);
    }
}
