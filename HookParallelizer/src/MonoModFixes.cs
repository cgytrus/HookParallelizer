using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.RuntimeDetour.Platforms;

namespace HookParallelizer;

// im so tired of fixing monomod bugs
public static class MonoModFixes {
    public static void Apply() {
        FixPinnedMethods();
        FixNativeDetourChangeTarget();
        // i could include the DetourContext.Dispose and priority sorting fixes here but its irrelevant to this mod
    }

    private static readonly FieldInfo _pinnedMethodsInfo =
        AccessTools.Field(typeof(DetourRuntimeILPlatform), "PinnedMethods");
    private static readonly FieldInfo _pinnedHandlesInfo =
        AccessTools.Field(typeof(DetourRuntimeILPlatform), "PinnedHandles");
    private static void FixPinnedMethods() {
        _ = new ILHook(
            typeof(DetourRuntimeILPlatform).GetMethod(nameof(DetourRuntimeILPlatform.Pin)),
            il => {
                ILCursor cursor = new(il);
                cursor.GotoNext(x =>
                    x.MatchStfld<DetourRuntimeILPlatform.MethodPinInfo>(
                        nameof(DetourRuntimeILPlatform.MethodPinInfo.Count)
                    )
                );
                cursor.Emit(OpCodes.Ldarg, 0);
                cursor.Emit(OpCodes.Ldfld, _pinnedMethodsInfo);
                cursor.Emit(OpCodes.Ldarg, 1);
                cursor.Emit(OpCodes.Ldloc, 1);
                cursor.Emit(OpCodes.Callvirt, _pinnedMethodsInfo.FieldType.GetMethod("set_Item"));
            }
        );

        // make sure stuff that got pinned before the fix was applied also gets added
        IDictionary pinnedMethods = (IDictionary)_pinnedMethodsInfo.GetValue(DetourHelper.Runtime);
        IDictionary pinnedHandles = (IDictionary)_pinnedHandlesInfo.GetValue(DetourHelper.Runtime);
        AccessTools.FieldRef<object, DetourRuntimeILPlatform.MethodPinInfo> pinRef =
            AccessTools.FieldRefAccess<DetourRuntimeILPlatform.MethodPinInfo>(
                _pinnedMethodsInfo.FieldType.GenericTypeArguments[1], "Pin"
            );
        lock (pinnedMethods) {
            lock (pinnedHandles) {
                foreach (DictionaryEntry pinnedHandle in pinnedHandles)
                    pinnedMethods[pinRef(pinnedHandle.Value).Method] = pinnedHandle.Value;
            }
        }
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
    private static void FixNativeDetourChangeTarget() {
        // just reimplement it idc
        _ = new Hook(
            typeof(NativeDetour).GetMethod(nameof(NativeDetour.ChangeTarget)),
            On_NativeDetour_ChangeTarget
        );
    }

    private static readonly AccessTools.FieldRef<NativeDetour, NativeDetourData> _dataRef =
        AccessTools.FieldRefAccess<NativeDetour, NativeDetourData>("_Data");
    private static readonly AccessTools.FieldRef<NativeDetour, nint> _backupNativeRef =
        AccessTools.FieldRefAccess<NativeDetour, nint>("_BackupNative");
    private static void On_NativeDetour_ChangeTarget(NativeDetour self, nint newTarget) {
        if (!self.IsValid)
            throw new ObjectDisposedException(nameof(NativeDetour));

        ref nint backupNative = ref _backupNativeRef(self);
        ref NativeDetourData data = ref _dataRef(self);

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
}
