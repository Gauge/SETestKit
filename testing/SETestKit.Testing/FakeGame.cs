using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml.Serialization;
using ProtoBuf.Meta;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;

namespace SETestKit.Testing
{
    /// <summary>A packet a mod sent: channel, bytes, recipient (0: the server, or everyone), how.</summary>
    public sealed record SentMessage(ushort Channel, byte[] Data, ulong To, bool Reliable, string Via);

    /// <summary>
    /// The real game assemblies with MyAPIGateway's common services faked, for one machine role:
    /// <see cref="Server"/> (a player hosting), <see cref="DedicatedServer"/> or <see cref="Client"/>.
    /// Installs on creation, removes on Dispose. Every service is a <see cref="Fake{T}"/>, so a test
    /// adds or overrides any member with On/Returns; anything nobody set up throws, naming the member.
    ///
    /// What works out of the box:
    ///   Utilities    XML and binary serialization (the game's XmlSerializer and protobuf-net), world,
    ///                local and global storage in memory, notifications and chat messages recorded,
    ///                InvokeOnGameThread queued until <see cref="Pump"/>, IsDedicated
    ///   Multiplayer  IsServer, MyId, ServerId, secure and legacy message handlers, every Send*
    ///                recorded in <see cref="Sent"/>, <see cref="Deliver"/> to hand a packet to the mod
    ///   Session      IsServer, OnlineMode, SessionSettings, no local player
    ///   Entities     GetEntityById / TryGetEntityById / EntityExists over <see cref="World"/>
    ///   Parallel     StartBackground and Start run at once, or wait for RunBackground with DeferBackground
    ///   Players      no players, nobody controlling anything
    ///
    /// Tests swap static services, so a test assembly using it must not run tests in parallel:
    /// [assembly: CollectionBehavior(DisableTestParallelization = true)]
    /// </summary>
    public sealed class FakeGame : IDisposable
    {
        public readonly Fake<IMyUtilities> Utilities = Fake<IMyUtilities>.Create();
        public readonly Fake<IMyMultiplayer> Multiplayer = Fake<IMyMultiplayer>.Create();
        public readonly Fake<IMySession> Session = Fake<IMySession>.Create();
        public readonly Fake<IMyEntities> Entities = Fake<IMyEntities>.Create();
        public readonly Fake<IMyParallelTask> Parallel = Fake<IMyParallelTask>.Create();
        public readonly Fake<IMyPlayerCollection> Players = Fake<IMyPlayerCollection>.Create();

        /// <summary>Storage files, keyed "TypeName/fileName" (world, local) or "fileName" (global).</summary>
        public readonly Dictionary<string, string> WorldStorage = new();
        public readonly Dictionary<string, string> LocalStorage = new();
        public readonly Dictionary<string, string> GlobalStorage = new();
        public readonly List<string> Notifications = new();
        public readonly List<(string Sender, string Text)> Messages = new();
        public readonly List<SentMessage> Sent = new();
        /// <summary>Entities GetEntityById finds, by id.</summary>
        public readonly Dictionary<long, IMyEntity> World = new();
        /// <summary>Work queued with InvokeOnGameThread, run by <see cref="Pump"/>.</summary>
        public readonly Queue<Action> GameThread = new();
        /// <summary>When set, Parallel work waits in <see cref="Background"/> until <see cref="RunBackground"/>.</summary>
        public bool DeferBackground;
        public readonly Queue<Action> Background = new();

        public bool IsServer { get; }
        public bool IsDedicated { get; }
        public ulong MyId { get; }
        public ulong ServerId { get; }

        readonly Dictionary<ushort, List<Action<ushort, byte[], ulong, bool>>> secureHandlers = new();
        readonly Dictionary<ushort, List<Action<byte[]>>> legacyHandlers = new();
        /// <summary>Takes what the mod sends, when this machine is part of a <see cref="FakeNetwork"/>.</summary>
        internal Action<SentMessage> Carry;

        public static FakeGame Server(ulong steamId = 1) => new(isServer: true, isDedicated: false, myId: steamId, serverId: steamId);
        public static FakeGame DedicatedServer(ulong serverId = 1) => new(isServer: true, isDedicated: true, myId: serverId, serverId: serverId);
        public static FakeGame Client(ulong steamId = 2, ulong serverId = 1) => new(isServer: false, isDedicated: false, myId: steamId, serverId: serverId);

        /// <summary>
        /// The object builder registries the game fills at startup; without them XmlSerializer cannot
        /// resolve a block's xsi:type.
        /// </summary>
        static FakeGame()
        {
            foreach (var name in new[] { "VRage", "VRage.Game", "SpaceEngineers.ObjectBuilders", "Sandbox.Common", "Sandbox.Game", "SpaceEngineers.Game" })
            {
                Assembly assembly;
                try { assembly = Assembly.Load(name); } catch (FileNotFoundException) { continue; }
                VRage.ObjectBuilders.MyObjectBuilderType.RegisterFromAssembly(assembly, true);
                try { VRage.MyXmlSerializerManager.RegisterFromAssembly(assembly); } catch (InvalidOperationException) { }
                VRage.ObjectBuilders.Private.MyObjectBuilderSerializerKeen.RegisterFromAssembly(assembly);
            }
            if (MyLog.Default == null)
                MyLog.Default = new MyLog();
        }

        public FakeGame(bool isServer = true, bool isDedicated = false, ulong myId = 1, ulong serverId = 1)
        {
            IsServer = isServer; IsDedicated = isDedicated; MyId = myId; ServerId = serverId;

            Utilities
                .On("SerializeToBinary", (_, a) => ToBinary(a[0]))
                .On("SerializeFromBinary", (m, a) => FromBinary(m.ReturnType, (byte[])a[0]))
                .On("SerializeToXML", (_, a) => ToXml(a[0]))
                .On("SerializeFromXML", (m, a) => FromXml(m.ReturnType, (string)a[0]))
                .On("FileExistsInWorldStorage", a => WorldStorage.ContainsKey(TypedKey(a)))
                .On("ReadFileInWorldStorage", a => Reader(WorldStorage, TypedKey(a)))
                .On("WriteFileInWorldStorage", a => Writer(WorldStorage, TypedKey(a)))
                .On("DeleteFileInWorldStorage", a => WorldStorage.Remove(TypedKey(a)))
                .On("FileExistsInLocalStorage", a => LocalStorage.ContainsKey(TypedKey(a)))
                .On("ReadFileInLocalStorage", a => Reader(LocalStorage, TypedKey(a)))
                .On("WriteFileInLocalStorage", a => Writer(LocalStorage, TypedKey(a)))
                .On("DeleteFileInLocalStorage", a => LocalStorage.Remove(TypedKey(a)))
                .On("FileExistsInGlobalStorage", a => GlobalStorage.ContainsKey((string)a[0]))
                .On("ReadFileInGlobalStorage", a => Reader(GlobalStorage, (string)a[0]))
                .On("WriteFileInGlobalStorage", a => Writer(GlobalStorage, (string)a[0]))
                .On("DeleteFileInGlobalStorage", a => GlobalStorage.Remove((string)a[0]))
                .On("ShowNotification", a => { Notifications.Add((string)a[0]); return null; })
                .On("ShowMessage", a => { Messages.Add(((string)a[0], (string)a[1])); return null; })
                .On("SendMessage", a => { Messages.Add(("", (string)a[0])); return null; })
                .On("InvokeOnGameThread", a => { GameThread.Enqueue((Action)a[0]); return null; })
                .Ignore("add_MessageEntered", "remove_MessageEntered", "add_MessageEnteredSender", "remove_MessageEnteredSender")
                .Returns("get_IsDedicated", isDedicated);

            Multiplayer
                .Returns("get_IsServer", isServer)
                .Returns("get_MultiplayerActive", true)
                .Returns("get_MyId", myId)
                .Returns("get_ServerId", serverId)
                .On("IsServerPlayer", a => isServer)
                .On("RegisterSecureMessageHandler", a => { Add(secureHandlers, a); return null; })
                .On("UnregisterSecureMessageHandler", a => { Remove(secureHandlers, a); return null; })
                .On("RegisterMessageHandler", a => { Add(legacyHandlers, a); return null; })
                .On("UnregisterMessageHandler", a => { Remove(legacyHandlers, a); return null; })
                .On("SendMessageToServer", a => Send(a, 0, "server"))
                .On("SendMessageToOthers", a => Send(a, 0, "others"))
                .On("SendMessageTo", a => Send(a, (ulong)a[2], "to"));

            Session
                .Returns("get_IsServer", isServer)
                .Returns("get_OnlineMode", MyOnlineModeEnum.PUBLIC)
                .Returns("get_SessionSettings", new MyObjectBuilder_SessionSettings())
                .Returns("get_Player", null)
                .Returns("get_LocalHumanPlayer", null);

            Entities
                .On("GetEntityById", a => a[0] is long id && World.TryGetValue(id, out var e) ? e : null)
                .On("EntityExists", a => a[0] is long id && World.ContainsKey(id))
                .On("TryGetEntityById", a =>
                {
                    IMyEntity e = null;
                    bool found = a[0] is long id && World.TryGetValue(id, out e);
                    a[1] = e;
                    return found;
                });

            Parallel
                .On("StartBackground", a => { Run(a); return null; })
                .On("Start", a => { Run(a); return null; });

            Players
                .On("GetPlayers", a => null)
                .On("GetPlayerControllingEntity", a => null);

            MyAPIGateway.Utilities = Utilities.Object;
            MyAPIGateway.Multiplayer = Multiplayer.Object;
            MyAPIGateway.Session = Session.Object;
            MyAPIGateway.Entities = Entities.Object;
            MyAPIGateway.Parallel = Parallel.Object;
            MyAPIGateway.Players = Players.Object;
        }

        object Send(object[] a, ulong to, string via)
        {
            bool reliable = a.Length < 4 ? (a.Length < 3 || a[2] is not bool b || b) : a[3] is not bool r || r;
            var message = new SentMessage((ushort)a[0], (byte[])a[1], to, reliable, via);
            if (!reliable && message.Data.Length > 1024) return false;  // the game refuses these
            Sent.Add(message);
            Carry?.Invoke(message);
            return true;
        }

        static void Add<T>(Dictionary<ushort, List<T>> handlers, object[] a)
        {
            if (!handlers.TryGetValue((ushort)a[0], out var list)) handlers[(ushort)a[0]] = list = new List<T>();
            list.Add((T)a[1]);
        }

        static void Remove<T>(Dictionary<ushort, List<T>> handlers, object[] a)
        {
            if (handlers.TryGetValue((ushort)a[0], out var list)) list.Remove((T)a[1]);
        }

        void Run(object[] a)
        {
            Action work = a.Length > 0 ? a[0] as Action : null;
            Action callback = a.Length > 1 ? a[1] as Action : null;
            if (work == null) throw new NotImplementedException("Parallel: only Action overloads are faked; add an On(...) for this one");
            Action both = () => { work(); callback?.Invoke(); };
            if (DeferBackground) Background.Enqueue(both); else both();
        }

        /// <summary>Hands a packet to the mod's handler on that channel, as the game does on receipt.</summary>
        public void Deliver(ushort channel, byte[] data, ulong sender, bool fromServer = true)
        {
            if (!HasHandler(channel)) throw new InvalidOperationException($"nothing registered a message handler on channel {channel}");
            Receive(channel, data, sender, fromServer);
        }

        /// <summary>Every handler on the channel, legacy ones first, as the game calls them. None: the packet is ignored.</summary>
        internal void Receive(ushort channel, byte[] data, ulong sender, bool fromServer)
        {
            if (legacyHandlers.TryGetValue(channel, out var legacy))
                foreach (var handler in legacy) handler(data);
            if (secureHandlers.TryGetValue(channel, out var secure))
                foreach (var handler in secure) handler(channel, data, sender, fromServer);
        }

        public bool HasHandler(ushort channel) => secureHandlers.TryGetValue(channel, out var s) && s.Count > 0 || legacyHandlers.TryGetValue(channel, out var l) && l.Count > 0;

        /// <summary>Runs work queued for the game thread, including work that work queues.</summary>
        public void Pump() { while (GameThread.Count > 0) GameThread.Dequeue()(); }
        public void RunBackground() { while (Background.Count > 0) Background.Dequeue()(); }

        public void Dispose()
        {
            MyAPIGateway.Utilities = null;
            MyAPIGateway.Multiplayer = null;
            MyAPIGateway.Session = null;
            MyAPIGateway.Entities = null;
            MyAPIGateway.Parallel = null;
            MyAPIGateway.Players = null;
        }

        // --- serialization, as the game's MyAPIUtilities does it ---------------------------------

        public static byte[] ToBinary(object value)
        {
            using var ms = new MemoryStream();
            RuntimeTypeModel.Default.Serialize(ms, value);
            return ms.ToArray();
        }

        public static object FromBinary(Type type, byte[] data)
        {
            using var ms = new MemoryStream(data);
            return RuntimeTypeModel.Default.Deserialize(ms, null, type);
        }

        public static T FromBinary<T>(byte[] data) => (T)FromBinary(typeof(T), data);

        public static string ToXml(object value)
        {
            // XmlTextWriter, as the game effectively uses: it lets Keen's object builder serializers
            // write their raw xsi:type attribute, which .NET's default writer rejects.
            var serializer = new XmlSerializer(value.GetType());
            using var w = new StringWriter();
            using (var xw = new System.Xml.XmlTextWriter(w) { Formatting = System.Xml.Formatting.Indented })
                serializer.Serialize(xw, value);
            return w.ToString();
        }

        public static object FromXml(Type type, string xml)
        {
            var serializer = new XmlSerializer(type);
            using var r = new StringReader(xml);
            return serializer.Deserialize(r);
        }

        public static T FromXml<T>(string xml) => (T)FromXml(typeof(T), xml);

        // --- statics -------------------------------------------------------------------------------

        /// <summary>
        /// Puts static fields back to their type's default (null, 0, false), for mods that keep state
        /// in statics between sessions. Names may be private. Throws for a name that doesn't exist.
        /// </summary>
        public static void ResetStatics(Type type, params string[] fields)
        {
            foreach (var name in fields)
            {
                var f = type.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? throw new MissingFieldException(type.FullName, name);
                f.SetValue(null, f.FieldType.IsValueType ? Activator.CreateInstance(f.FieldType) : null);
            }
        }

        static string TypedKey(object[] a) => ((Type)a[1]).Name + "/" + (string)a[0];

        static TextReader Reader(Dictionary<string, string> store, string key)
            => store.TryGetValue(key, out var text) ? new StringReader(text) : throw new FileNotFoundException(key);

        static TextWriter Writer(Dictionary<string, string> store, string key) => new CommitWriter(text => store[key] = text);

        /// <summary>A writer whose text is kept when it is closed, as storage files are.</summary>
        sealed class CommitWriter(Action<string> commit) : StringWriter
        {
            bool done;
            protected override void Dispose(bool disposing)
            {
                if (!done) { done = true; commit(ToString()); }
                base.Dispose(disposing);
            }
        }
    }
}
