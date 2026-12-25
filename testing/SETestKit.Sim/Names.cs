using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using SETestKit.Testing;
using VRage.Collections;
using VRage.Game;
using VRage.ObjectBuilders;

/// <summary>
/// For setk selftest: two threads ask for the name of the same definition at the same moment, which the game does while it
/// loads loose items. Without its patch (Patches.NamesAddedTwice) the engine waits forever.
/// </summary>
static class Names
{
    const int Patience = 2000;      // milliseconds; both threads need a few

    internal static int Race()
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
        Check("from the game's own assembly, which has it inlined", Meet(id =>
        {
            var definition = (MyDefinitionBase)RuntimeHelpers.GetUninitializedObject(typeof(MyDefinitionBase));
            definition.Id = id;
            return definition.ToString();
        }));
        Check("a mod's own dictionary still refuses the same key twice", Refuses());
        return failed == 0 ? 0 : 1;
    }

    /// <summary>What went wrong, or null.</summary>
    static string Meet(Func<MyDefinitionId, string> name)
    {
        // A thread's first use of the game's text buffer comes after it missed the name and before it adds it: there they wait for each other.
        FieldInfo buffer = typeof(MyDefinitionId).GetField("m_reusableStringBuilder", BindingFlags.Static | BindingFlags.NonPublic);
        if (buffer == null || buffer.FieldType != typeof(ThreadLocal<StringBuilder>))
            return "MyDefinitionId.m_reusableStringBuilder is gone, so nothing makes the threads meet: see how the game names definitions now";
        int met = 0;
        var both = new Barrier(2);
        buffer.SetValue(null, new ThreadLocal<StringBuilder>(() =>
        {
            if (both.SignalAndWait(Patience))
                Interlocked.Increment(ref met);
            return new StringBuilder();
        }));

        string subtype = "Names" + Guid.NewGuid().ToString("N");
        var id = new MyDefinitionId(default(MyObjectBuilderType), subtype);
        var found = new string[2];
        var threads = Enumerable.Range(0, 2).Select(i => new Thread(() =>
        {
            try { found[i] = name(id); }
            catch (Exception e) { found[i] = e.GetType().Name + ": " + e.Message; }
        }) { IsBackground = true }).ToList();
        threads.ForEach(t => t.Start());
        bool done = threads.All(t => t.Join(2 * Patience));
        if (met != 2)
            return "the threads did not meet, so this shows nothing";
        if (!done)
        {
            typeof(MyDefinitionId).GetField("m_cacheRwLocked", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, new MyConcurrentDictionary<MyDefinitionId, string>(1000, MyDefinitionId.Comparer));     // for the next check
            return "the threads wait for each other forever";
        }
        return found.All(f => f == "(null)/" + subtype) ? null : "expected (null)/" + subtype + " twice, found " + string.Join(" and ", found);
    }

    static string Refuses()
    {
        var own = new MyConcurrentDictionary<MyDefinitionId, object>();
        var id = new MyDefinitionId(default(MyObjectBuilderType), "Own");
        own.Add(id, "first");
        try { own.Add(id, "second"); }
        catch (ArgumentException) { return Equals(own[id], "first") ? null : "it changed the value"; }
        return "it took it";
    }
}
