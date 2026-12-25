using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using VRage.Collections;
using VRage.Game;
using VRage.ObjectBuilders;

namespace SETestKit.Testing
{
    /// <summary>
    /// For setk selftest: two threads ask for the name of the same definition at the same moment, as they can while a world
    /// loads. Without Patches.NamesAddedTwice they wait forever. Run in a process of its own: threads that wait stay until it ends.
    /// </summary>
    public static class Names
    {
        const int Patience = 2000;      // milliseconds; both threads need a few

        public static int Race()
        {
            Patches.Apply();
            int failed = 0;
            void Check(string what, string problem)
            {
                if (problem != null)
                    failed++;
                Console.WriteLine("names: " + what + ": " + (problem ?? "ok"));
            }
            Check("from another assembly", Meet(id => id.ToString()));
            Check("as an object", Meet(id => string.Format("{0}", id)));
            Check("from the game's own assembly", Meet(id =>       // where ToString is inlined, when the game is precompiled (Natives)
            {
                var definition = (MyDefinitionBase)RuntimeHelpers.GetUninitializedObject(typeof(MyDefinitionBase));
                definition.Id = id;
                return definition.ToString();
            }));
            Check("another dictionary of names refuses the same key twice", Refuses("first", "second"));
            Check("a dictionary of objects refuses the same key twice", Refuses(new object(), new object()));
            Check("a dictionary of lists refuses the same key twice", Refuses(new List<int>(), new List<int>()));
            return failed == 0 ? 0 : 1;
        }

        /// <summary>What went wrong, or null.</summary>
        static string Meet(Func<MyDefinitionId, string> name)
        {
            int met = 0;
            var both = new Barrier(2);
            string subtype = "Names" + Guid.NewGuid().ToString("N");
            var id = new MyDefinitionId(default(MyObjectBuilderType), subtype);
            var found = new string[2];
            var threads = Enumerable.Range(0, 2).Select(i => new Thread(() =>
            {
                try { found[i] = name(id); }
                catch (Exception e) { found[i] = e.GetType().Name + ": " + e.Message; }
            }) { IsBackground = true }).ToList();

            // A thread's first use of the game's text buffer comes after it missed the name and before it adds it: there they wait for each other.
            var buffer = MyDefinitionId.m_reusableStringBuilder;
            MyDefinitionId.m_reusableStringBuilder = new ThreadLocal<StringBuilder>(() =>
            {
                if (both.SignalAndWait(Patience))
                    Interlocked.Increment(ref met);
                return new StringBuilder();
            });
            bool done;
            try
            {
                threads.ForEach(t => t.Start());
                done = threads.All(t => t.Join(2 * Patience));
            }
            finally { MyDefinitionId.m_reusableStringBuilder = buffer; }
            if (met != 2)
                return "the threads did not meet, so this shows nothing: see how MyDefinitionId.ToString works now";
            if (!done)
            {
                MyDefinitionId.m_cacheRwLocked = new MyConcurrentDictionary<MyDefinitionId, string>(1000, MyDefinitionId.Comparer);     // for the next check
                return "the threads wait for each other forever";
            }
            return found.All(f => f == "(null)/" + subtype) ? null : "expected (null)/" + subtype + " twice, found " + string.Join(" and ", found);
        }

        static string Refuses<T>(T first, T second) where T : class
        {
            var own = new MyConcurrentDictionary<MyDefinitionId, T>();
            var id = new MyDefinitionId(default(MyObjectBuilderType), "Own");
            own.Add(id, first);
            try { own.Add(id, second); }
            catch (ArgumentException) { return ReferenceEquals(own[id], first) ? null : "it changed the value"; }
            return "it took it";
        }
    }
}
