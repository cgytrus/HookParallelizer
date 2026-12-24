using System.Runtime.CompilerServices;
using BepInEx;

namespace HookParallelizer;

public sealed partial class Plugin : BaseUnityPlugin {
    private Plugin() {
        Log.Setup(Logger);
        RuntimeHelpers.RunClassConstructor(typeof(MonoModFixes).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(DummyDetour).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(ParallelDetourManager).TypeHandle);
    }
}
