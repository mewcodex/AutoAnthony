using System.Diagnostics;
using ChaosCardGenerator;
using MegaCrit.Sts2.Core.Logging;

namespace AutoAnthony;

/// <summary>
/// Diagnostics compiled into development builds. Release call sites omit both the calls and their arguments.
/// </summary>
internal static class ChaosDiagnostics
{
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
    internal static bool VerboseRuntime { get; } = string.Equals(
        Environment.GetEnvironmentVariable("AUTOANTHONY_VERBOSE_RUNTIME"), "1", StringComparison.Ordinal);

    internal static bool PerformanceTracing { get; } = string.Equals(
        Environment.GetEnvironmentVariable("AUTOANTHONY_PERF_TRACE"), "1", StringComparison.Ordinal);
#endif

    [Conditional("AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS")]
    internal static void Trace(string message)
    {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        if (VerboseRuntime) Log.Info(message);
#endif
    }

    [Conditional("AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS")]
    internal static void TraceTrigger(string category, int slot, GeneratorOperation operation)
    {
#if AUTOANTHONY_DEVELOPMENT_DIAGNOSTICS
        if (VerboseRuntime)
            Log.Info($"[AutoAnthony] Fired {category} trigger {operation.Template} for slot {slot}.");
#endif
    }
}
