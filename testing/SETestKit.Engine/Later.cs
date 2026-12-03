using System;
using System.Collections.Concurrent;
using System.Threading;
using HarmonyLib;
using Havok;
using ParallelTasks;

namespace SETestKit.Testing
{
    /// <summary>
    /// The game's background work, done at the end of each tick on one thread of its own while the game waits, so that a
    /// test runs the same every time. Only while a world loads do loops that allow it get several threads.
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
                    ThreadPool.UnsafeQueueUserWorkItem(Help, task, false);
            else if (Loading && task.Item.Callback == null && task.Item.DataCallback == null)
                task.DoWork();
            else
                Waiting.Enqueue(task);
        }

        static void Help(Task task)
        {
            if (!HkBaseSystem.IsThreadInitialized)      // models would load without their collision shapes
                HkBaseSystem.InitThread("Help");
            task.DoWork();
        }

        static readonly SemaphoreSlim Begin = new SemaphoreSlim(0), Done = new SemaphoreSlim(0);
        static Thread worker;

        /// <summary>What is waiting now. Work that starts more work has that done next time.</summary>
        internal static void Work()
        {
            if (Waiting.IsEmpty)
                return;
            if (worker == null)
            {
                worker = new Thread(Worker) { IsBackground = true, Name = "Later" };
                worker.Start();
            }
            Begin.Release();
            Done.Wait();
        }

        static void Worker()
        {
            HkBaseSystem.InitThread("Later");
            while (true)
            {
                Begin.Wait();
                Task task;
                for (int count = Waiting.Count; count > 0 && Waiting.TryDequeue(out task); count--)
                    task.DoWork();
                Done.Release();
            }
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
