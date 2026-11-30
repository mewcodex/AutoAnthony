using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;

namespace AutoAnthony;

/// <summary>
/// Keeps the real choice transaction inside its async execution chain. Context-less native hooks may inherit it,
/// but never from another player, a concurrent task, or a task whose owning card play has already finished.
/// </summary>
internal static class ChaosChoiceContext
{
    private static readonly AsyncLocal<Scope?> Current = new();

    internal sealed class Scope(PlayerChoiceContext context, Scope? parent) : IDisposable
    {
        internal PlayerChoiceContext Context { get; } = context;
        internal Scope? Parent { get; } = parent;
        internal bool Active { get; private set; } = true;

        // Harmony's postfix runs as soon as the async method returns its Task, not when that Task finishes.
        internal void RestoreCaller() => Current.Value = Parent;
        internal void Close() => Active = false;
        public void Dispose()
        {
            Close();
            RestoreCaller();
        }
    }

    internal static Scope Enter(PlayerChoiceContext context)
    {
        var scope = new Scope(context, Current.Value);
        Current.Value = scope;
        return scope;
    }

    internal static PlayerChoiceContext Resolve(PlayerChoiceContext context, ulong ownerId)
    {
        if (UnavailableContext(context) is not { } unavailable) return context;
        for (var scope = Current.Value; scope is not null; scope = scope.Parent)
        {
            // A closed scope is a lifetime barrier: a detached continuation must not fall back to its grandparent.
            if (!scope.Active) break;
            if (UnavailableContext(scope.Context) is not null) continue;
            return scope.Context.OwnerId is null || scope.Context.OwnerId == ownerId ? scope.Context : unavailable;
        }
        return unavailable;
    }

    private static ThrowingPlayerChoiceContext? UnavailableContext(PlayerChoiceContext context)
    {
        // Native OnPlayWrapper always branches, even around a context that cannot begin a choice. Such a
        // branch has no owner or action type and can only delegate back to ThrowingPlayerChoiceContext.
        // Keep every genuinely interactive branch intact so vanilla can route remote choices to their owner.
        while (context is BranchingPlayerChoiceContext branch
               && branch.GetType() == typeof(BranchingPlayerChoiceContext))
            context = OriginalContext(branch);
        return context as ThrowingPlayerChoiceContext;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_originalContext")]
    private static extern ref PlayerChoiceContext OriginalContext(BranchingPlayerChoiceContext context);

    internal static async Task Complete(Task task, Scope scope)
    {
        try { await task; }
        finally { scope.Close(); }
    }
}
