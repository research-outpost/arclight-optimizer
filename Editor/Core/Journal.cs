using System;
using System.Collections.Generic;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // What was done and how to take it back. Plain C#, so its rules are tested without Unity.
    internal sealed class Journal
    {
        private readonly Stack<Action> undo = new Stack<Action>();

        // Undo is noted first, so a change that stops half-way is taken back too: undo must be safe after any part of change.
        internal void Do(Action change, Action undo) { this.undo.Push(undo); change(); }

        // For a step that catches its own failure: all of the change, or none of it when it throws.
        internal static void Whole(Action<Journal> change)
        {
            var journal = new Journal();
            try { change(journal); }
            catch
            {
                foreach (var e in journal.TakeBack()) UnityEngine.Debug.LogException(e);
                throw;
            }
        }

        // Newest first. An undo that throws does not keep older ones from running; the exceptions are returned.
        internal List<Exception> TakeBack()
        {
            var failed = new List<Exception>();
            while (undo.Count > 0)
                try { undo.Pop()(); }
                catch (Exception e) { failed.Add(e); }
            return failed;
        }
    }
}
