using System;
using System.Collections.Concurrent;
using System.Threading;
using HarmonyLib;
using ParallelTasks;

namespace SETestKit.Testing
{
    /// <summary>
    /// The game's background work, done on the game's own thread at the end of each tick, so that a test runs the same
    /// every time. Only while a world loads do loops that allow it get threads of their own.
    /// </summary>
    internal sealed class Later : IWorkScheduler
    {
        static readonly ConcurrentQueue<Task> Waiting = new ConcurrentQueue<Task>();
        internal static bool Loading;

        public int ThreadCount { get { return 1; } }

        public void Schedule(Task task)
        {
            if (Loading && task.Item.Work.Options.MaximumThreads > 1)
                for (int i = 0; i < Math.Min(4, Environment.ProcessorCount / 2); i++)
                    ThreadPool.UnsafeQueueUserWorkItem(t => t.DoWork(), task, false);
            else if (Loading)
                task.DoWork();
            else
                Waiting.Enqueue(task);
        }

        /// <summary>What is waiting now. Work that starts more work has that done next time.</summary>
        internal static void Work()
        {
            Task task;
            for (int count = Waiting.Count; count > 0 && Waiting.TryDequeue(out task); count--)
                task.DoWork();
        }

        public bool WaitForTasksToFinish(TimeSpan timeout) { return true; }
        public void ScheduleOnEachWorker(Action action) { action(); }
        public int ReadAndClearExecutionTime() { return 0; }
        public void SuspendThreads(TimeSpan timeout) { }
        public void ResumeThreads() { }

        /// <summary>Nobody else would do the work being waited for.</summary>
        [HarmonyPatch(typeof(WorkItem), "Wait")]
        static class Wait
        {
            static void Prefix(WorkItem __instance, int id)
            {
                if (__instance.RunCount == id)
                    __instance.DoWork(id);
            }
        }
    }
}
