using System.Reflection;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Orbs;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;

namespace AutoAnthony
{
    /// <summary>
    /// Tracks the precise interval in which the native Orb channel command has evoked an Orb to make room but has not
    /// yet enqueued its own Orb. AfterOrbEvoked hooks run inside that interval. A generated channel effect must leave
    /// the reserved vacancy open; otherwise the suspended outer command resumes into OrbQueue.TryEnqueue while the
    /// queue is full and faults the entire card action.
    /// </summary>
    internal static class ChaosOrbChannelContext
    {
        internal sealed class Frame(Frame? parent, OrbQueue? queue, OrbModel orb, bool pendingEnqueue)
        {
            internal Frame? Parent { get; } = parent;
            internal OrbQueue? Queue { get; } = queue;
            internal OrbModel Orb { get; } = orb;
            internal volatile bool PendingEnqueue = pendingEnqueue;
            internal volatile bool Active = true;
        }

        private static readonly AsyncLocal<Frame?> CurrentFrame = new();

        internal static int ReservedVacancies(OrbQueue queue)
        {
            var count = 0;
            for (var frame = CurrentFrame.Value; frame is { Active: true }; frame = frame.Parent)
                if (frame.PendingEnqueue && ReferenceEquals(frame.Queue, queue)) count++;
            return count;
        }

        internal static Frame Push(OrbQueue? queue, OrbModel orb, bool pendingEnqueue)
        {
            var frame = new Frame(CurrentFrame.Value, queue, orb, pendingEnqueue);
            CurrentFrame.Value = frame;
            return frame;
        }

        internal static void RestoreCaller(Frame frame) => CurrentFrame.Value = frame.Parent;

        internal static Frame? PendingForEnqueue(OrbQueue queue, OrbModel orb) =>
            CurrentFrame.Value is { Active: true, PendingEnqueue: true } frame
            && ReferenceEquals(frame.Queue, queue) && ReferenceEquals(frame.Orb, orb) ? frame : null;

        internal static async Task Complete(Task task, Frame frame)
        {
            try { await task; }
            finally { frame.Active = false; }
        }
    }
}

namespace AutoAnthony.Patches
{
    [HarmonyPatch]
    internal static class ChaosOrbChannelContextPatch
    {
        private static MethodBase TargetMethod() => AccessTools.Method(typeof(OrbCmd), nameof(OrbCmd.Channel),
            [typeof(PlayerChoiceContext), typeof(OrbModel), typeof(Player)])
            ?? throw new MissingMethodException(typeof(OrbCmd).FullName, nameof(OrbCmd.Channel));

        private static void Prefix(Player player, OrbModel orb, out ChaosOrbChannelContext.Frame __state)
        {
            var queue = player.PlayerCombatState?.OrbQueue;
            __state = ChaosOrbChannelContext.Push(queue, orb, queue is { Capacity: > 0 }
                                                  && queue.Orbs.Count >= queue.Capacity);
        }

        // The async method has already captured the frame in its ExecutionContext before this synchronous postfix
        // restores the caller. Nested Channel calls therefore receive a child frame without leaking state afterward.
        private static void Postfix(ref Task __result, ChaosOrbChannelContext.Frame __state)
        {
            ChaosOrbChannelContext.RestoreCaller(__state);
            __result = ChaosOrbChannelContext.Complete(__result, __state);
        }

        private static void Finalizer(Exception? __exception, ChaosOrbChannelContext.Frame? __state)
        {
            if (__exception is null || __state is null) return;
            __state.Active = false;
            ChaosOrbChannelContext.RestoreCaller(__state);
        }
    }

    [HarmonyPatch(typeof(OrbQueue), nameof(OrbQueue.TryEnqueue))]
    internal static class ChaosOrbEnqueueCompletionPatch
    {
        private static void Prefix(OrbQueue __instance, OrbModel orb, out ChaosOrbChannelContext.Frame? __state) =>
            __state = ChaosOrbChannelContext.PendingForEnqueue(__instance, orb);

        private static void Postfix(ref Task<bool> __result, ChaosOrbChannelContext.Frame? __state)
        {
            if (__state is not null) __result = Observe(__result, __state);
        }

        private static async Task<bool> Observe(Task<bool> original, ChaosOrbChannelContext.Frame frame)
        {
            var enqueued = await original;
            if (enqueued) frame.PendingEnqueue = false;
            return enqueued;
        }
    }
}
