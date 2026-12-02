using System;
using System.Collections.Generic;
using System.Linq;

namespace RimExodus.Maps
{
    /// <summary>
    /// Per-game map topology transitions. Consumers enqueue complete operations that create,
    /// remove, transfer between, or focus maps; REF drains them before collecting the next
    /// render-plan set. Work queued while a batch is running belongs to the following frame.
    /// </summary>
    public sealed class MapFrameTransitions
    {
        private readonly List<Action> pending = new List<Action>();

        public void Queue(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            pending.Add(action);
        }

        internal void Run()
        {
            if (pending.Count == 0) return;
            Action[] batch = pending.ToArray();
            pending.Clear();
            for (int i = 0; i < batch.Length; i++)
            {
                try { batch[i](); }
                catch
                {
                    pending.InsertRange(0, batch.Skip(i + 1));
                    throw;
                }
            }
        }

        internal void Clear() => pending.Clear();
    }
}
