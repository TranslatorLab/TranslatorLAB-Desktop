#nullable disable
using System.Runtime.CompilerServices;
using System.Threading;

namespace EnCn.LiveTranslator.UnityPlugin
{
    // Identity is local to the managed binding, never sent as a game state value.
    // Avoid GetInstanceID: Unity 6.5 marks that native API as an obsolete error.
    internal static class UnityComponentIdentity
    {
        private static readonly ConditionalWeakTable<object, Identity> Identities = new ConditionalWeakTable<object, Identity>();
        private static int _next;
        internal static int Get(object target) => Identities.GetValue(target, _ => new Identity(Interlocked.Increment(ref _next))).Value;
        private sealed class Identity
        {
            internal readonly int Value;
            internal Identity(int value) { Value = value; }
        }
    }
}
