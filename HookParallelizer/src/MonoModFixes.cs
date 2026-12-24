using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.RuntimeDetour.Platforms;

namespace HookParallelizer;

// im so tired of fixing monomod bugs
public static class MonoModFixes {
    static MonoModFixes() {
        FixPinnedMethods();
        FixNativeDetourChangeTarget();
        // i could include the DetourContext.Dispose and priority sorting fixes here but its irrelevant to this mod
    }

    private static void FixPinnedMethods() {
        FieldInfo pinnedMethodsInfo = AccessTools.Field(
            typeof(DetourRuntimeILPlatform),
            nameof(DetourRuntimeILPlatform.PinnedMethods)
        );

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
                cursor.Emit(OpCodes.Ldfld, pinnedMethodsInfo);
                cursor.Emit(OpCodes.Ldarg, 1);
                cursor.Emit(OpCodes.Ldloc, 1);
                cursor.Emit(OpCodes.Callvirt, pinnedMethodsInfo.FieldType.GetMethod("set_Item"));
            }
        );

        // make sure stuff that got pinned before the fix was applied also gets added
        DetourRuntimeILPlatform runtime = (DetourRuntimeILPlatform)DetourHelper.Runtime;
        Dictionary<MethodBase, DetourRuntimeILPlatform.PrivateMethodPin> pinnedMethods = runtime.PinnedMethods;
        Dictionary<RuntimeMethodHandle, DetourRuntimeILPlatform.PrivateMethodPin> pinnedHandles = runtime.PinnedHandles;
        lock (pinnedMethods) {
            lock (pinnedHandles) {
                // ReSharper disable once SuggestVarOrType_Elsewhere
                foreach (var pinnedHandle in pinnedHandles)
                    pinnedMethods[pinnedHandle.Value.Pin.Method] = pinnedHandle.Value;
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

    private static readonly AccessTools.FieldRef<NativeDetour, nint> _backupNativeRef =
        AccessTools.FieldRefAccess<NativeDetour, nint>(nameof(NativeDetour._BackupNative));
    private static void On_NativeDetour_ChangeTarget(NativeDetour self, nint newTarget) {
        if (!self.IsValid)
            throw new ObjectDisposedException(nameof(NativeDetour));

        NativeDetourData oldData = self._Data;
        self._Data = DetourHelper.Native.Create(self._Data.Method, newTarget);

        if (self._Data.Size != oldData.Size) {
            DetourHelper.Native.MakeWritable(oldData);
            DetourHelper.Native.Copy(self._BackupNative, oldData.Method, oldData.Type);
            DetourHelper.Native.MakeExecutable(oldData);
            DetourHelper.Native.FlushICache(oldData);
            DetourHelper.Native.MemFree(self._BackupNative);
            _backupNativeRef(self) = DetourHelper.Native.MemAlloc(self._Data.Size);
            DetourHelper.Native.Copy(self._Data.Method, self._BackupNative, self._Data.Type);
        }

        DetourHelper.Native.MakeWritable(self._Data);
        DetourHelper.Native.Apply(self._Data);
        DetourHelper.Native.MakeExecutable(self._Data);
        DetourHelper.Native.FlushICache(self._Data);

        DetourHelper.Native.Free(oldData);
    }
}
