using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using SpaceEngineers.Game.World;
using VRage;
using VRage.Collections;
using VRage.FileSystem;
using VRage.Game;
using VRage.GameServices;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.Reflection;
using VRage.Scripting;
using VRage.Voxels;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>Game methods replaced because they need Windows or the .NET Framework, or to load faster.</summary>
    internal static class Patches
    {
        internal static void Apply()
        {
            Assembly.Load("SixLabors.ImageSharp");      // Harmony finds types by name only in what is loaded
            var harmony = new Harmony("SETestKit");
            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(Patches).Assembly))
                try { harmony.CreateClassProcessor(type).Patch(); }
                catch (Exception e) { Console.WriteLine("SETestKit: the patch " + type.FullName + " does not fit this game: " + (e.InnerException ?? e).Message); }
        }

        // Hosted and joined engines have nobody to choose a spawn in the medical screen. Offline, a world that loads without
        // the player's body, as a dedicated server saves it, opens that screen, which pauses the game before the bridge is ready.
        [HarmonyPatch(typeof(MySpaceRespawnComponent), "OnLocalRespawnRequest")]
        static class AutomaticRespawn
        {
            static bool Prefix(string __0, Color __1)
            {
                if (!Network.Active && !Later.Loading)
                    return true;
                MyPlayerCollection.RespawnRequest(MySession.Static.LocalHumanPlayer == null, false, 0L, null, 0, __0, __1);
                return false;
            }
        }

        /// <summary>.NET refuses characters and names that the game writes: the .NET Framework did not check them.</summary>
        [HarmonyPatch(typeof(XmlSerializer), "Serialize", typeof(TextWriter), typeof(object))]
        static class ToText
        {
            static bool Prefix(XmlSerializer __instance, TextWriter textWriter, object o) { return Write(__instance, new XmlTextWriter(textWriter), o); }
        }

        [HarmonyPatch(typeof(XmlSerializer), "Serialize", typeof(Stream), typeof(object))]
        static class ToStream
        {
            static bool Prefix(XmlSerializer __instance, Stream stream, object o) { return Write(__instance, new XmlTextWriter(stream, null), o); }
        }

        static bool Write(XmlSerializer serializer, XmlTextWriter writer, object o)
        {
            writer.Formatting = Formatting.Indented;
            writer.Indentation = 2;
            serializer.Serialize(writer, o);
            writer.Flush();
            return false;
        }

        /// <summary>The game's picture decoder relies on reads that return all they were asked for.</summary>
        [HarmonyPatch("SixLabors.ImageSharp.Formats.Png.Zlib.ZlibInflateStream", "InitializeInflateStream")]
        static class Pictures
        {
            static void Postfix(Stream __instance, ref DeflateStream ___compressedStream)
            {
                if (___compressedStream != null)
                    ___compressedStream = new Whole(__instance);
            }

            sealed class Whole : DeflateStream
            {
                internal Whole(Stream from) : base(from, CompressionMode.Decompress, true) { }

                public override int Read(byte[] into, int at, int count)
                {
                    int total = 0, read;
                    while (total < count && (read = base.Read(into, at + total, count - total)) > 0)
                        total += read;
                    return total;
                }
            }
        }

        /// <summary>The game asks .NET whether a mod or the game has a file, and .NET knows no Windows paths on Linux: AnyCaseFiles does.</summary>
        static IEnumerable<CodeInstruction> AnyCase(IEnumerable<CodeInstruction> code)
        {
            MethodInfo exists = Look.Method(typeof(File), nameof(File.Exists), BindingFlags.Static | BindingFlags.Public, new[] { typeof(string) });
            MethodInfo gameExists = Look.Method(typeof(MyFileSystem), "FileExists", BindingFlags.Static | BindingFlags.Public, new[] { typeof(string) });
            return exists != null && gameExists != null ? code.MethodReplacer(exists, gameExists) : code;
        }

        [HarmonyPatch(typeof(MyAPIUtilities), "VRage.Game.ModAPI.IMyUtilities.FileExistsInModLocation")]
        static class ModFiles
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { return AnyCase(code); }
        }

        [HarmonyPatch(typeof(MyAPIUtilities), "VRage.Game.ModAPI.IMyUtilities.FileExistsInGameContent")]
        static class ContentFiles
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) { return AnyCase(code); }
        }

        /// <summary>Mods draw their own pictures, which nobody sees, as they do in the game.</summary>
        [HarmonyPatch(typeof(MySessionComponentGeneratedTextures), "IsSupported", MethodType.Getter)]
        static class Textures
        {
            static bool Prefix(ref bool __result) { __result = true; return false; }
        }

        /// <summary>Use the game's own C# planet distance field instead of the stubbed native VrPlanetShape.</summary>
        [HarmonyPatch(typeof(MyPlanetShapeProvider), MethodType.Constructor, typeof(Vector3), typeof(float), typeof(MyPlanetGeneratorDefinition), typeof(MyHeightCubemap), typeof(MyPlanetTextureMapProvider))]
        static class ManagedPlanetShape
        {
            static void Postfix(ref VrPlanetShape ___m_nativeShape)
            {
                ___m_nativeShape?.Dispose();
                ___m_nativeShape = null;
            }
        }

        [HarmonyPatch(typeof(MyPlanetShapeProvider), "GetValue")]
        static class ManagedPlanetGetValue
        {
            static bool Prefix(MyPlanetShapeProvider __instance, VrPlanetShape ___m_nativeShape, int face, ref Vector2 texcoord, out Vector3 localNormal, ref float __result)
            {
                if (___m_nativeShape != null)
                {
                    localNormal = Vector3.Backward;
                    return true;
                }
                float value = __instance.GetValueForPositionCacheless(face, ref texcoord, out localNormal);
                __result = __instance.HeightRatio != 0f ? (value - __instance.MinHillHeight) / __instance.HeightRatio : 0f;
                return false;
            }
        }

        [HarmonyPatch(typeof(MyPlanetShapeProvider), "GetHeight")]
        static class ManagedPlanetGetHeight
        {
            static bool Prefix(MyPlanetShapeProvider __instance, VrPlanetShape ___m_nativeShape, int face, ref Vector2 texcoord, out Vector3 localNormal, ref float __result)
            {
                if (___m_nativeShape != null)
                {
                    localNormal = Vector3.Backward;
                    return true;
                }
                __result = __instance.GetValueForPositionCacheless(face, ref texcoord, out localNormal) + __instance.Radius;
                return false;
            }
        }

        /// <summary>
        /// Two threads that load entities can both miss a definition's name in the game's cache and both add it. The second add throws
        /// inside the cache's lock, and .NET, unlike the .NET Framework, asks the key for its name to say which it was: that waits for
        /// the same lock forever. Not a patch of ToString, because the precompiled game has copies of it inlined elsewhere.
        /// </summary>
        [HarmonyPatch(typeof(MyConcurrentDictionary<MyDefinitionId, string>), "Add", typeof(MyDefinitionId), typeof(string))]
        static class NamesAddedTwice
        {
            // .NET runs dictionaries with values of any class through this code, so neither has to be what the game's method says.
            static bool Prefix(object __instance, MyDefinitionId key, object value)
            {
                if (!ReferenceEquals(__instance, MyDefinitionId.m_cacheRwLocked))
                    return true;
                MyDefinitionId.m_cacheRwLocked[key] = (string)value;
                return false;
            }
        }

        /// <summary>For the menu that Escape opens.</summary>
        [HarmonyPatch(typeof(Sandbox.Game.Screens.Helpers.MyGuiControlNews), "DownloadNews")]
        static class NoNews
        {
            static bool Prefix() { return false; }
        }

        /// <summary>There is no main menu, and main-menu preloading would bypass the base-game definition cache on reload.</summary>
        [HarmonyPatch(typeof(MyDefinitionManager), "PreloadDefinitions")]
        static class SkipMainMenuPreload
        {
            static bool Prefix()
            {
                return false;
            }
        }

        /// <summary>Models load on demand in MyModels.GetModelOnlyData, so eager background preloading is unnecessary.</summary>
        [HarmonyPatch(typeof(MySession), "PreloadModels")]
        static class SkipModelPreload
        {
            static bool Prefix()
            {
                return false;
            }
        }

        /// <summary>Filter to MyObjectBuilder_Base subclasses before sorting by full name instead of sorting every type in the assembly.</summary>
        [HarmonyPatch(typeof(MyObjectBuilderType), "RegisterFromAssembly", typeof(Assembly), typeof(bool))]
        static class FastObjectBuilderTypeRegistration
        {
            static bool Prefix(Assembly assembly, bool registerLegacyNames)
            {
                if (assembly == null)
                    return false;
                Type baseType = typeof(MyObjectBuilder_Base);
                var matched = new List<Type>();
                foreach (Type type in assembly.GetTypes())
                    if (baseType.IsAssignableFrom(type) && !MyObjectBuilderType.m_typeByName.ContainsKey(type.Name))
                        matched.Add(type);
                matched.Sort(FullyQualifiedNameComparer.Default);
                foreach (Type type in matched)
                {
                    if (MyObjectBuilderType.m_typeByName.ContainsKey(type.Name))
                        continue;
                    var builderType = new MyObjectBuilderType(type);
                    var runtimeId = new MyRuntimeObjectBuilderId(++MyObjectBuilderType.m_idCounter);
                    MyObjectBuilderType.m_typeById.Add(runtimeId, builderType);
                    MyObjectBuilderType.m_idByType.Add(builderType, runtimeId);
                    MyObjectBuilderType.m_typeByName.Add(type.Name, builderType);
                    if (registerLegacyNames && type.Name.StartsWith(MyObjectBuilderType.LEGACY_TYPE_PREFIX))
                        MyObjectBuilderType.RegisterLegacyName(builderType, type.Name.Substring(MyObjectBuilderType.LEGACY_TYPE_PREFIX.Length));
                    object[] attributes = type.GetCustomAttributes(typeof(MyObjectBuilderDefinitionAttribute), true);
                    if (attributes.Length != 0)
                    {
                        var definition = (MyObjectBuilderDefinitionAttribute)attributes[0];
                        if (!string.IsNullOrEmpty(definition.LegacyName))
                            MyObjectBuilderType.RegisterLegacyName(builderType, definition.LegacyName);
                    }
                }
                return false;
            }
        }

        /// <summary>Keep the base game's scenario definitions in memory across reloads, like the other definition builders.</summary>
        [HarmonyPatch(typeof(MyDefinitionManager), "LoadScenarios", typeof(MyModContext), typeof(MyDefinitionManager.DefinitionSet), typeof(bool))]
        static class CachedBaseScenarios
        {
            static MyObjectBuilder_ScenarioDefinitions read;

            static bool Prefix(MyDefinitionManager __instance, MyModContext context, MyDefinitionManager.DefinitionSet definitionSet, bool failOnDebug)
            {
                if (!context.IsBaseGame)
                    return true;
                if (read == null)
                {
                    string file = Path.Combine(context.ModPathData, "Scenarios.sbx");
                    if (!MyFileSystem.FileExists(file))
                        return false;
                    read = __instance.Load<MyObjectBuilder_ScenarioDefinitions>(file);
                    if (read == null)
                        return true;
                }
                if (read.Scenarios != null)
                    MyDefinitionManager.InitScenarioDefinitions(context, definitionSet.m_definitionsById, definitionSet.m_scenarioDefinitions, read.Scenarios, failOnDebug);
                __instance.MergeDefinitions();
                return false;
            }
        }

        /// <summary>The game compiles an empty dummy programmable block on every load just to warm up Roslyn.</summary>
        [HarmonyPatch(typeof(IVRageScriptingFunctions), "CompileIngameScriptAsync")]
        static class SkipDummyScript
        {
            static bool Prefix(string assemblyName, string program, ref List<Message> diagnostics, ref Task<Assembly> __result)
            {
                if (assemblyName == "Dummy" && string.IsNullOrEmpty(program))
                {
                    diagnostics = new List<Message>();
                    __result = Task.FromResult<Assembly>(null);
                    return false;
                }
                return true;
            }
        }

        /// <summary>Local mods have no Steam workshop record; MyMultiplayerLobby and MyDedicatedServerBase ask for their size.</summary>
        [HarmonyPatch(typeof(MyObjectBuilder_Checkpoint.ModItem), "GetModData")]
        static class LocalModData
        {
            static readonly MyWorkshopItem Empty = new MyWorkshopItem();

            static bool Prefix(MyWorkshopItem ___m_workshopItem, ref MyWorkshopItem __result)
            {
                if (___m_workshopItem != null)
                    return true;
                __result = Empty;
                return false;
            }
        }

        /// <summary>Receive the server's world snapshot directly on joined clients, bypassing Workshop checks and progress screens.</summary>
        [HarmonyPatch(typeof(MyJoinGameHelper), "WorldReceived")]
        static class ClientWorldReceived
        {
            static bool Prefix(MyObjectBuilder_World world, MyMultiplayerBase multiplayer)
            {
                if (Network.OnWorldReceived == null)
                    return true;
                Network.OnWorldReceived(world, multiplayer);
                return false;
            }
        }

        /// <summary>Keep lockstep clients on the server's exact simulation clock instead of wall-clock drift or frame delays.</summary>
        [HarmonyPatch(typeof(MyReplicationClient), "GetSimulationUpdateTime")]
        static class LockstepClientTime
        {
            static bool Prefix(ref VRage.Library.Utils.MyTimeSpan __result)
            {
                if (!Network.Active || Network.IsServer)
                    return true;
                __result = Sandbox.MySandboxGame.Static.SimulationTimeWithSpeed;
                return false;
            }
        }

        [HarmonyPatch(typeof(MyReplicationClient), "UpdateAfter")]
        static class LockstepClientUpdateAfter
        {
            static bool Prefix(MyReplicationClient __instance)
            {
                if (!Network.Active || Network.IsServer)
                    return true;
                __instance.Timestamp = Sandbox.MySandboxGame.Static.SimulationTimeWithSpeed;
                return false;
            }
        }

        /// <summary>
        /// Offline replication never sends events over the network. Register only static event owners up front,
        /// register instance types on first use, and skip building network serializers and validators.
        /// </summary>
        static class OfflineReplication
        {
            static readonly ConditionalWeakTable<MyTypeTable, object> OfflineTables = new ConditionalWeakTable<MyTypeTable, object>();
            static readonly ConditionalWeakTable<MyEventTable, object> OfflineEvents = new ConditionalWeakTable<MyEventTable, object>();
            static readonly MethodInfo MakeOfflineSite = typeof(OfflineReplication).GetMethod(nameof(CreateSite), BindingFlags.Static | BindingFlags.NonPublic);

            [ThreadStatic]
            static bool registeringOffline;

            [HarmonyPatch(typeof(MyReplicationLayerBase), "RegisterFromAssembly", typeof(IEnumerable<Assembly>))]
            static class RegisterAssemblies
            {
                static bool Prefix(MyReplicationLayerBase __instance, IEnumerable<Assembly> assemblies)
                {
                    if (!(__instance is MyReplicationSingle))
                        return true;
                    OfflineTables.GetOrCreateValue(__instance.m_typeTable);
                    OfflineEvents.GetOrCreateValue(__instance.m_typeTable.m_staticEventTable);
                    foreach (Assembly assembly in assemblies)
                    {
                        if (assembly == null)
                            continue;
                        foreach (Type type in assembly.GetTypes())
                            if (Attribute.IsDefined(type, typeof(StaticEventOwnerAttribute)) || typeof(IMyEventOwner).IsAssignableFrom(type))
                                __instance.m_typeTable.m_staticEventTable.AddStaticEvents(type);
                    }
                    return false;
                }
            }

            [HarmonyPatch(typeof(MyTypeTable), "Get", typeof(Type))]
            static class LazyTypeLookup
            {
                static void Prefix(MyTypeTable __instance, Type type)
                {
                    if (!OfflineTables.TryGetValue(__instance, out _) || __instance.m_typeLookup.ContainsKey(type))
                        return;
                    bool previous = registeringOffline;
                    registeringOffline = true;
                    try { __instance.Register(type); }
                    finally { registeringOffline = previous; }
                }
            }

            [HarmonyPatch(typeof(MyEventTable), "RegisterEvents", typeof(Type), typeof(BindingFlags))]
            static class FastRegisterEvents
            {
                static bool Prefix(MyEventTable __instance, Type type, BindingFlags flags)
                {
                    if (!registeringOffline && !OfflineEvents.TryGetValue(__instance, out _))
                        return true;
                    List<(EventAttribute attribute, MethodInfo method)> found = null;
                    foreach (MethodInfo method in type.GetMethods(flags))
                    {
                        var attribute = method.GetCustomAttribute<EventAttribute>();
                        if (attribute == null || __instance.m_methodInfoLookup.ContainsKey(method))
                            continue;
                        if (found == null)
                            found = new List<(EventAttribute, MethodInfo)>();
                        found.Add((attribute, method));
                    }
                    if (found == null)
                        return false;
                    if (found.Count > 1)
                        found.Sort((a, b) => a.attribute.Order.CompareTo(b.attribute.Order));
                    foreach (var entry in found)
                    {
                        MethodInfo method = entry.method;
                        Type[] arguments =
                        {
                            method.IsStatic ? typeof(IMyEventOwner) : method.DeclaringType,
                            typeof(DBNull), typeof(DBNull), typeof(DBNull), typeof(DBNull), typeof(DBNull), typeof(DBNull)
                        };
                        ParameterInfo[] parameters = method.GetParameters();
                        for (int i = 0; i < parameters.Length; i++)
                            arguments[i + 1] = parameters[i].ParameterType;
                        var site = (VRage.Network.CallSite)MakeOfflineSite.MakeGenericMethod(arguments).Invoke(null, new object[] { __instance.Type, method, (uint)__instance.m_idToEvent.Count });
                        __instance.m_idToEvent.Add(site.Id, site);
                        __instance.m_methodInfoLookup.Add(method, site);
                    }
                    return false;
                }
            }

            static VRage.Network.CallSite CreateSite<T1, T2, T3, T4, T5, T6, T7>(MySynchronizedTypeInfo owner, MethodInfo info, uint id)
            {
                CallSiteInvoker<T1, T2, T3, T4, T5, T6, T7> handler = null;
                ICallSite generated = CodegenUtils.GetCallSite(info);
                if (generated is ICallSite<T1, T2, T3, T4, T5, T6, T7> typed)
                    handler = typed.Invoke;
                if (handler == null)
                {
                    ParameterExpression[] parameters = new[] { typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6), typeof(T7) }
                        .Select(type => Expression.Parameter(type.MakeByRefType())).ToArray();
                    Expression[] arguments = parameters.Skip(1).Where(parameter => parameter.Type != typeof(DBNull)).ToArray();
                    Expression body = info.IsStatic ? Expression.Call(info, arguments) : Expression.Call(parameters[0], info, arguments);
                    handler = Expression.Lambda<CallSiteInvoker<T1, T2, T3, T4, T5, T6, T7>>(body, parameters).Compile();
                }
                ServerAttribute server = info.GetCustomAttribute<ServerAttribute>();
                CallSiteFlags flags = CallSiteFlags.None;
                if (server != null) flags |= CallSiteFlags.Server;
                if (server is ServerInvokedAttribute) flags |= CallSiteFlags.ServerInvoked;
                if (info.HasAttribute<ClientAttribute>()) flags |= CallSiteFlags.Client;
                if (info.HasAttribute<BroadcastAttribute>()) flags |= CallSiteFlags.Broadcast;
                if (info.HasAttribute<BroadcastExceptAttribute>()) flags |= CallSiteFlags.BroadcastExcept;
                if (info.HasAttribute<ReliableAttribute>()) flags |= CallSiteFlags.Reliable;
                if (info.HasAttribute<RefreshReplicableAttribute>()) flags |= CallSiteFlags.RefreshReplicable;
                if (info.HasAttribute<BlockingAttribute>()) flags |= CallSiteFlags.Blocking;
                float radius = 0f;
                if (info.HasAttribute<DistanceRadiusAttribute>())
                {
                    radius = info.GetCustomAttribute<DistanceRadiusAttribute>().DistanceRadius;
                    flags |= CallSiteFlags.DistanceRadius;
                }
                if (info.HasAttribute<BroadcastTerminalInfoAttribute>()) flags |= CallSiteFlags.BroadcastTerminalInfo;
                VRage.Network.ValidationType validation = server != null ? server.ValidationFlags : VRage.Network.ValidationType.None;
                return new CallSite<T1, T2, T3, T4, T5, T6, T7>(owner, id, info, flags, handler, null, null, validation, radius);
            }
        }

        /// <summary>
        /// Each generated XML serializer normally fills a fresh name table with thousands of element names on every
        /// read, including every nested polymorphic block or definition. Reusing one name table and pooling initialized
        /// readers per thread skips those repeated lookups.
        /// </summary>
        static class FastXml
        {
            const string Soap12Encoding = "http://www.w3.org/2003/05/soap-encoding";

            [ThreadStatic]
            static NameTable threadNames;

            [ThreadStatic]
            static Dictionary<Type, ReaderPool> threadPools;

            static readonly ConcurrentDictionary<Type, bool> ReusableReaderTypes = new ConcurrentDictionary<Type, bool>();

            sealed class ReaderPool
            {
                internal XmlSerializationReader Template;
                internal readonly Stack<XmlSerializationReader> Free = new Stack<XmlSerializationReader>();
            }

            static NameTable Names()
            {
                return threadNames ?? (threadNames = new NameTable());
            }

            [HarmonyPatch(typeof(MyXmlTextReader), MethodType.Constructor, typeof(Stream), typeof(XmlReaderSettings))]
            static class SharedNameTable
            {
                static void Prefix(XmlReaderSettings settings)
                {
                    if (settings != null && settings.NameTable == null)
                        settings.NameTable = Names();
                }
            }

            [HarmonyPatch(typeof(XmlSerializer), "Deserialize", typeof(XmlReader), typeof(string), typeof(XmlDeserializationEvents))]
            static class PooledReader
            {
                static bool Prefix(XmlSerializer __instance, XmlReader xmlReader, string encodingStyle, XmlDeserializationEvents events, ref object __result)
                {
                    Type serializerType = __instance.GetType();
                    if (serializerType == typeof(XmlSerializer) || xmlReader == null || !ReferenceEquals(xmlReader.NameTable, threadNames))
                        return true;

                    Type poolKey = serializerType.BaseType == typeof(XmlSerializer) ? serializerType : serializerType.BaseType;
                    var pools = threadPools ?? (threadPools = new Dictionary<Type, ReaderPool>());
                    ReaderPool pool;
                    XmlSerializationReader reader;
                    if (!pools.TryGetValue(poolKey, out pool))
                    {
                        reader = CreateReader(__instance);
                        if (!CanReuse(reader.GetType()))
                        {
                            pools[poolKey] = null;
                            return true;
                        }
                        InitReader(reader, xmlReader, default(XmlDeserializationEvents), null);
                        Clear(reader);
                        pool = new ReaderPool { Template = reader };
                        pools[poolKey] = pool;
                        reader = (XmlSerializationReader)Clone(pool.Template);
                    }
                    else if (pool == null)
                        return true;
                    else if (pool.Free.Count > 0)
                        reader = pool.Free.Pop();
                    else
                        reader = (XmlSerializationReader)Clone(pool.Template);

                    EventsSender(ref events) = __instance;
                    ReaderField(reader) = xmlReader;
                    EventsField(reader) = events;
                    Soap12Field(reader) = encodingStyle == Soap12Encoding;

                    try
                    {
                        __result = DeserializeWithReader(__instance, reader);
                    }
                    catch (Exception error)
                    {
                        if (error is TargetInvocationException wrapped && wrapped.InnerException != null)
                            error = wrapped.InnerException;
                        var line = xmlReader as IXmlLineInfo;
                        if (line != null)
                            throw new InvalidOperationException("There is an error in XML document (" + line.LineNumber + ", " + line.LinePosition + ").", error);
                        throw new InvalidOperationException("There is an error in the XML document.", error);
                    }
                    finally
                    {
                        Clear(reader);
                        pool.Free.Push(reader);
                    }
                    return false;
                }
            }

            static bool CanReuse(Type readerType)
            {
                return ReusableReaderTypes.GetOrAdd(readerType, type =>
                {
                    for (Type current = type; current != null && current != typeof(XmlSerializationReader); current = current.BaseType)
                        if (current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                            .Any(field => field.FieldType != typeof(string) && field.FieldType != typeof(Hashtable)))
                            return false;
                    return true;
                });
            }

            static void Clear(XmlSerializationReader reader)
            {
                ReaderField(reader) = null;
                DocumentField(reader) = null;
                CallbacksField(reader) = null;
                TypesField(reader) = null;
                TypesReverseField(reader) = null;
                EventsField(reader) = default(XmlDeserializationEvents);
                TargetsField(reader) = null;
                ReferencedTargetsField(reader) = null;
                TargetsWithoutIdsField(reader) = null;
                FixupsField(reader) = null;
                CollectionFixupsField(reader) = null;
                Soap12Field(reader) = false;
                IsReturnValueField(reader) = false;
                DecodeNameField(reader) = true;
            }

            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CreateReader")]
            static extern XmlSerializationReader CreateReader(XmlSerializer serializer);

            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Deserialize")]
            static extern object DeserializeWithReader(XmlSerializer serializer, XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Init")]
            static extern void InitReader(XmlSerializationReader reader, XmlReader xmlReader, XmlDeserializationEvents events, string encodingStyle);

            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "MemberwiseClone")]
            static extern object Clone(object source);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_r")]
            static extern ref XmlReader ReaderField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_d")]
            static extern ref XmlDocument DocumentField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_callbacks")]
            static extern ref Hashtable CallbacksField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_types")]
            static extern ref Hashtable TypesField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_typesReverse")]
            static extern ref Hashtable TypesReverseField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_events")]
            static extern ref XmlDeserializationEvents EventsField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_targets")]
            static extern ref Hashtable TargetsField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_referencedTargets")]
            static extern ref Hashtable ReferencedTargetsField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_targetsWithoutIds")]
            static extern ref ArrayList TargetsWithoutIdsField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_fixups")]
            static extern ref ArrayList FixupsField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_collectionFixups")]
            static extern ref ArrayList CollectionFixupsField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_soap12")]
            static extern ref bool Soap12Field(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_isReturnValue")]
            static extern ref bool IsReturnValueField(XmlSerializationReader reader);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sender")]
            static extern ref object EventsSender(ref XmlDeserializationEvents events);

            [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_decodeName")]
            static extern ref bool DecodeNameField(XmlSerializationReader reader);
        }
    }
}
