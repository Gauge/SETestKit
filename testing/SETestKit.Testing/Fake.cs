using System;
using System.Collections.Generic;
using System.Reflection;

namespace SETestKit.Testing
{
    /// <summary>
    /// A stand-in for any game interface: calls are answered by handlers registered by member name
    /// (property getters are "get_Name", event subscriptions "add_Name"). Anything not registered
    /// throws, naming the member, so a test never silently runs on a default it did not choose.
    /// </summary>
    public class Fake<T> : DispatchProxy where T : class
    {
        readonly Dictionary<string, Func<MethodInfo, object[], object>> handlers = new();
        public readonly List<(string Name, object[] Args)> Calls = new();

        public T Object { get; private set; }

        public static Fake<T> Create()
        {
            T proxy = DispatchProxy.Create<T, Fake<T>>();
            var fake = (Fake<T>)(object)proxy;
            fake.Object = proxy;
            return fake;
        }

        public Fake<T> On(string member, Func<MethodInfo, object[], object> handler) { handlers[member] = handler; return this; }
        public Fake<T> On(string member, Func<object[], object> handler) => On(member, (_, a) => handler(a));
        public Fake<T> Returns(string member, object value) => On(member, (_, _) => value);
        /// <summary>Accepts and ignores the call (void methods, event add/remove).</summary>
        public Fake<T> Ignore(params string[] members) { foreach (var m in members) On(m, (_, _) => null); return this; }

        public int CallCount(string member) => Calls.FindAll(c => c.Name == member).Count;

        protected override object Invoke(MethodInfo method, object[] args)
        {
            Calls.Add((method.Name, args));
            if (handlers.TryGetValue(method.Name, out var handler))
            {
                object result = handler(method, args);
                // value-type returns (ParallelTasks.Task, bool, ...) cannot be null through a proxy
                if (result == null && method.ReturnType.IsValueType && method.ReturnType != typeof(void))
                    result = Activator.CreateInstance(method.ReturnType);
                return result;
            }
            throw new NotImplementedException($"{typeof(T).Name}.{method.Name} has no fake handler");
        }
    }
}
