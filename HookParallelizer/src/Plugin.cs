using System.Runtime.CompilerServices;
using BepInEx;

namespace HookParallelizer;

public sealed partial class Plugin : BaseUnityPlugin {
    private Plugin() {
        Log.Setup(Logger);
        RuntimeHelpers.RunClassConstructor(typeof(MonoModFixes).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(NativeDetourManager).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(PendingDetourManager).TypeHandle);
    }
}
