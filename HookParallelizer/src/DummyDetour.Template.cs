using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;

namespace HookParallelizer;

internal partial class DummyDetour {
    private static class Template {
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

        static Template() {
            MethodBase template = ((Delegate)DummyDetourTemplate).Method;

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
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DummyDetourTemplate(ulong p0, ulong p1, ulong p2, ulong p3) {
            DummyDetourImpl(Placeholder);
#if DEBUG // the using adds code even if it does nothing
            using (new Log.DebugNest()) {
                Log.Debug($"register args: {p0:x8} {p1:x8} {p2:x8} {p3:x8}");
            }
#endif

            // make sure the 4 parameters that are stored in registers get set in the registers
            // we do this by calling an empty method with 4 parameters
            DummyDetourPopArgs(p0, p1, p2, p3);

            // jump will be inserted here
        }

        // ReSharper disable UnusedParameter.Local
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DummyDetourPopArgs(ulong p0, ulong p1, ulong p2, ulong p3) { }
        // ReSharper restore UnusedParameter.Local

        public static (nint source, nint target) InstantiateFor(MethodBase sourceMethod) {
            nint sourceAddress = sourceMethod.GetNativeStart();

            nint targetAddress = DetourHelper.Native.MemAlloc((uint)_template.Length);
            Marshal.Copy(_template, 0, targetAddress, _template.Length);

            // replace ret with a jump back to target
            nint lastInstructionOffset = targetAddress + _template.Length - MaxNativeDetourPatchLength;
            NativeDetourData temp = DetourHelper.Native.Create(lastInstructionOffset, sourceAddress);
            DetourHelper.Native.Apply(temp);

            // replace placeholder with pointer to self method
            nint handle = GetPinnedMethodHandle(sourceMethod).Value;
            Log.Debug(handle.ToString("x"));
            unsafe {
                foreach (int offset in _templatePlaceholderOffsets) {
                    *(ulong*)(targetAddress + offset) = (ulong)handle;
                }
            }

            DetourHelper.Native.MakeExecutable(targetAddress, (uint)_template.Length);
            DetourHelper.Native.FlushICache(temp);
            DetourHelper.Native.Free(temp);

            return (sourceAddress, targetAddress);
        }
    }
}
