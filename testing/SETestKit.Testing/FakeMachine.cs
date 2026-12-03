using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace SETestKit.Testing
{
    /// <summary>
    /// One computer of a <see cref="FakeNetwork"/>. Code in <see cref="Do"/> and <see cref="Get{T}"/> runs on it:
    /// with its MyAPIGateway and its own copy of the mod. Values pass in and out through captured variables; the
    /// mod's own objects stay on the machine that made them, where the same variable finds them again.
    /// </summary>
    public sealed class FakeMachine
    {
        /// <summary>Its game, to set up further (Entities, Session...) and to read (Notifications, Sent...).</summary>
        public FakeGame Game { get; }
        /// <summary>Who plays on it; null on a dedicated server.</summary>
        public Fake<IMyPlayer> Player { get; }
        public ulong Id => Game.MyId;

        readonly Gateway gateway;
        readonly ModCopy copy = new();

        internal FakeMachine(FakeNetwork network, Func<FakeGame> create)
        {
            var outside = new Gateway();
            Game = create();
            Game.Carry = message => network.Send(this, message);
            if (!Game.IsDedicated)
            {
                Player = Fake<IMyPlayer>.Create()
                    .Returns("get_SteamUserId", Id).Returns("get_IdentityId", 1000 + (long)Id).Returns("get_DisplayName", "Player " + Id)
                    .Returns("get_IsBot", false).Returns("get_PromoteLevel", MyPromoteLevel.None);
                Game.Session.Returns("get_Player", Player.Object).Returns("get_LocalHumanPlayer", Player.Object);
            }
            Game.Players.On("GetPlayers", a =>
            {
                var filter = a.Length > 1 ? (Func<IMyPlayer, bool>)a[1] : null;
                ((List<IMyPlayer>)a[0])?.AddRange(network.Online.Where(p => filter == null || filter(p)));
                return null;
            });
            gateway = new Gateway();
            outside.Install();
        }

        public void Do(Action work) => Inside(() => copy.Run(work));

        public T Get<T>(Func<T> read)
        {
            object result = null;
            Inside(() => result = copy.Run(read));
            if (result == null || result is T) return (T)result;
            if (typeof(T).IsEnum) return (T)Enum.ToObject(typeof(T), result);
            throw new InvalidOperationException($"a {typeof(T).Name} cannot leave its machine: return the value you need from it");
        }

        internal void Inside(Action work)
        {
            var outside = new Gateway();
            gateway.Install();
            try { work(); }
            finally { outside.Install(); }
        }

        internal void Receive(SentMessage message, ulong sender, bool fromServer)
            => Inside(() => Game.Receive(message.Channel, message.Data, sender, fromServer));

        /// <summary>What MyAPIGateway held when this was created.</summary>
        sealed class Gateway
        {
            static readonly FieldInfo[] Fields = new[] { typeof(MyAPIGateway), typeof(MyAPIGatewayShortcuts) }
                .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                .Where(f => !f.IsLiteral && !f.IsInitOnly).ToArray();

            readonly object[] values = Fields.Select(f => f.GetValue(null)).ToArray();

            public void Install() { for (int i = 0; i < Fields.Length; i++) Fields[i].SetValue(null, values[i]); }
        }

        /// <summary>
        /// The test assembly (with the mod compiled into it) and its project references, loaded again: the same code
        /// with its own statics. A lambda from the test is run as its counterpart in here.
        /// </summary>
        sealed class ModCopy : AssemblyLoadContext
        {
            const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            readonly ConditionalWeakTable<object, object> counterparts = new();
            string folder;

            /// <summary>Projects have a .pdb beside them; the game, xunit and other packages do not.</summary>
            static bool IsMod(string path) => path != "" && Path.GetFileName(path) != "SETestKit.Testing.dll" && File.Exists(Path.ChangeExtension(path, ".pdb"));
            static bool IsMod(Assembly assembly) => !assembly.IsDynamic && IsMod(assembly.Location);
            static bool IsMod(Type type) => type.HasElementType ? IsMod(type.GetElementType()) : IsMod(type.Assembly) || type.GetGenericArguments().Any(IsMod);
            static bool IsMod(object value) => value is Delegate d ? IsMod(d.Method.DeclaringType) : value != null && IsMod(value.GetType());

            protected override Assembly Load(AssemblyName name)
            {
                string path = Path.Combine(folder, name.Name + ".dll");
                return File.Exists(path) && IsMod(path) ? LoadFromAssemblyPath(path) : null;
            }

            public object Run(Delegate work)
            {
                if (!IsMod(work))
                    return work.DynamicInvoke();
                folder ??= Path.GetDirectoryName(work.Method.Module.Assembly.Location);
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                var local = (Delegate)Enter(work, seen, "");
                try { return local.Method.Invoke(local.Target, BindingFlags.DoNotWrapExceptions, null, null, null); }
                finally { seen.Clear(); Leave(work.Target, seen); }
            }

            Type Here(Type type)
            {
                if (type.IsSZArray)
                    return Here(type.GetElementType()).MakeArrayType();
                if (type.IsConstructedGenericType)
                    return Here(type.GetGenericTypeDefinition()).MakeGenericType(type.GetGenericArguments().Select(Here).ToArray());
                return IsMod(type.Assembly) ? LoadFromAssemblyPath(type.Assembly.Location).ManifestModule.ResolveType(type.MetadataToken) : type;
            }

            static bool IsClosure(Type type) => type.IsDefined(typeof(CompilerGeneratedAttribute), false);

            static IEnumerable<FieldInfo> Fields(object value)
            {
                for (var type = value.GetType(); type != null; type = type.BaseType)
                    foreach (var field in type.GetFields(Declared))
                        if (!field.IsStatic)
                            yield return field;
            }

            FieldInfo Here(FieldInfo field) => Here(field.DeclaringType).GetField(field.Name, Declared);

            /// <summary>The value for use in here.</summary>
            object Enter(object value, HashSet<object> seen, string name)
            {
                if (!IsMod(value))
                    return value;
                if (value is Delegate d)
                {
                    var method = Here(d.Method.DeclaringType).GetMethods(Declared).First(m => m.MetadataToken == d.Method.MetadataToken);
                    if (method.IsGenericMethodDefinition)
                        method = method.MakeGenericMethod(d.Method.GetGenericArguments().Select(Here).ToArray());
                    return method.CreateDelegate(Here(d.GetType()), d.Target == null ? null : EnterObject(d.Target, seen));
                }
                if (value is Enum)
                    return Enum.ToObject(Here(value.GetType()), value);
                if (IsClosure(value.GetType()) || name == "<>4__this")
                    return EnterObject(value, seen);
                throw new InvalidOperationException($"{name} is a {value.GetType().Name} made outside this machine. Make it inside Do, and it is this machine's own");
            }

            /// <summary>The counterpart of the object a lambda captured its variables in.</summary>
            object EnterObject(object original, HashSet<object> seen)
            {
                var counterpart = counterparts.GetValue(original, o => RuntimeHelpers.GetUninitializedObject(Here(o.GetType())));
                if (!seen.Add(original))
                    return counterpart;
                foreach (var field in Fields(original))
                {
                    object value = field.GetValue(original);
                    var here = Here(field);
                    if (value != null || !IsMod(here.GetValue(counterpart)))  // else: this machine's own, kept from before
                        here.SetValue(counterpart, Enter(value, seen, field.Name));
                }
                return counterpart;
            }

            /// <summary>Copies captured variables back out, except the mod's own objects.</summary>
            void Leave(object original, HashSet<object> seen)
            {
                if (original == null || !seen.Add(original) || !counterparts.TryGetValue(original, out var counterpart))
                    return;
                foreach (var field in Fields(original))
                {
                    object value = Here(field).GetValue(counterpart);
                    if (!IsMod(value) && !(value == null && IsMod(field.FieldType)))
                        field.SetValue(original, value);
                    else if (value is Enum && field.FieldType.IsEnum)
                        field.SetValue(original, Enum.ToObject(field.FieldType, value));
                    else if (field.GetValue(original) is { } inner && !(inner is Delegate))
                        Leave(inner, seen);
                }
            }
        }
    }
}
