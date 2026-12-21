using System;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using JetBrains.Annotations;
using MonoMod.RuntimeDetour;

namespace HookParallelizer;

[PublicAPI]
internal static class Log {
    public static ManualLogSource source { get; set; } = null!;

    private static MethodInfo _logEventArgsToString = typeof(LogEventArgs).GetMethod(nameof(LogEventArgs.ToString))!;

    [ThreadStatic] private static int _nestLevel;
    [ThreadStatic] private static int _nestCountOffset;
    [ThreadStatic] private static Hook? _nestHook;
    [ThreadStatic] private static StringBuilder? _logBuilder;

    public struct Nest : IDisposable {
        public Nest() {
            if (_nestLevel == 0) {
                _nestHook ??= new Hook(
                    _logEventArgsToString,
                    On_LogEventArgs_ToString,
                    new HookConfig { ManualApply = true }
                );

                _nestCountOffset = source.SourceName.Length + GetThreadName().Length;
                _nestHook.Apply();
            }
            _nestLevel++;
        }

        public void Dispose() {
            _nestLevel--;
            if (_nestLevel == 0) {
                _nestCountOffset = 0;
                _nestHook!.Undo();
            }
        }
    }

    public static void Error(object data) {
        Add(LogLevel.Error, data);
    }

    public static void Warn(object data) {
        Add(LogLevel.Warning, data);
    }

    public static void Info(object data) {
        Add(LogLevel.Info, data);
    }

    [Conditional("DEBUG")]
    public static void Debug(object data) {
        Add(LogLevel.Debug, data);
    }

    private static void Add(LogLevel level, object data) {
        if (_nestLevel == 0) {
            string thread = GetThreadName();
            if (thread.Length != 0) {
                data = $"[{thread}] {data}";
            }
        }
        source.Log(level, data);
    }

    // reimplement bepinex LogEventArgs.ToString using StringBuilder and with nesting and thread name
    private static string On_LogEventArgs_ToString(LogEventArgs self) {
        _logBuilder ??= new StringBuilder();

        _logBuilder.Append($"[{self.Level,-7}:");

        int nestCount = _nestLevel * 2;
        if (nestCount != 0)
            nestCount += _nestCountOffset;

        string src = self.Source.SourceName;
        string thread = GetThreadName();

        int initSourceLength = src.Length;
        int initThreadLength = thread.Length;

        TruncateWithNest(ref src, ref thread, ref nestCount);

        bool isSourceTruncated = src.Length != initSourceLength;
        bool isThreadTruncated = thread.Length != initThreadLength;

        _logBuilder.Append(isSourceTruncated ? $"{src,9}>] " : $"{src,10}] ");

        if (thread.Length != 0 && (nestCount != 0 || self.Source == source)) {
            _logBuilder.Append('[');
            _logBuilder.Append(thread);
            if (isThreadTruncated)
                _logBuilder.Append('>');
            _logBuilder.Append("] ");
        }

        _logBuilder.Append(' ', nestCount);

        _logBuilder.Append(self.Data);

        string str = _logBuilder.ToString();
        _logBuilder.Clear();
        return str;
    }

    // ReSharper disable once CognitiveComplexity
    private static void TruncateWithNest(ref string src, ref string thread, ref int nestCount) {
        int initSourceLen = Math.Max(src.Length, 10);
        int initThreadLen = thread.Length;

        if (nestCount != 0)
            nestCount -= initSourceLen + initThreadLen;

        if (nestCount >= 0)
            return;

        int needsCollapse = -nestCount;

        if (initThreadLen == 0) { // no thread
            int sourceLen = Math.Max(initSourceLen - needsCollapse, 2);
            if (sourceLen < src.Length)
                src = src[..(sourceLen - 1)];
        }
        else {
            int sourceCollapse = needsCollapse / 2;
            int threadCollapse = needsCollapse - sourceCollapse;

            int sourceLen = Math.Max(initSourceLen - sourceCollapse, 2);
            int threadLen = Math.Max(initThreadLen - threadCollapse, 2);

            sourceCollapse = initSourceLen - sourceLen;
            threadCollapse = initThreadLen - threadLen;
            int remainder = needsCollapse - sourceCollapse - threadCollapse;
            if (remainder > 0)
                sourceLen = Math.Max(sourceLen - remainder, 2);

            if (sourceLen < src.Length)
                src = src[..(sourceLen - 1)];
            if (threadLen < thread.Length)
                thread = thread[..(threadLen - 1)];
        }
    }

    private static string GetThreadName() {
        Thread current = Thread.CurrentThread;
        if (current.Name is not null)
            return current.Name;
        int id = current.ManagedThreadId;
        // hardcode main thread as empty
        return id == 1 ? "" : $"Thread {id}";
    }
}
