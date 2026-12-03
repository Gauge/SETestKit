using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using HarmonyLib;
using Sandbox.Definitions;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Scripting;

namespace SETestKit.Testing
{
    /// <summary>Game methods replaced because they need Windows or the .NET Framework, or to load faster.</summary>
    internal static class Patches
    {
        internal static void Apply()
        {
            new Harmony("SETestKit").PatchAll(typeof(Patches).Assembly);
        }

        /// <summary>.NET 9 refuses the attribute name "xsi:type" in one piece.</summary>
        [HarmonyPatch(typeof(CustomRootWriter), "Init")]
        static class XmlType
        {
            static bool Prefix(CustomRootWriter __instance, string customRootType, XmlWriter target)
            {
                __instance.m_target = target;
                __instance.m_customRootType = customRootType;
                __instance.m_currentDepth = 0;
                target.WriteAttributeString("type", "http://www.w3.org/2001/XMLSchema-instance", customRootType);
                return false;
            }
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

        /// <summary>Keep the base game's scenario definitions in memory across reloads, like the other definition builders.</summary>
        [HarmonyPatch(typeof(MyDefinitionManager), "LoadScenarios", typeof(MyModContext), typeof(MyDefinitionManager.DefinitionSet), typeof(bool))]
        static class CachedBaseScenarios
        {
            static bool Prefix(MyDefinitionManager __instance, MyModContext context, MyDefinitionManager.DefinitionSet definitionSet, bool failOnDebug)
            {
                if (!context.IsBaseGame)
                    return true;
                if (DefinitionCache.BaseScenarios == null)
                {
                    string file = Path.Combine(context.ModPathData, "Scenarios.sbx");
                    if (!MyFileSystem.FileExists(file))
                        return false;
                    DefinitionCache.BaseScenarios = __instance.Load<MyObjectBuilder_ScenarioDefinitions>(file);
                    if (DefinitionCache.BaseScenarios == null)
                        return true;
                }
                if (DefinitionCache.BaseScenarios.Scenarios != null)
                    MyDefinitionManager.InitScenarioDefinitions(context, definitionSet.m_definitionsById, definitionSet.m_scenarioDefinitions, DefinitionCache.BaseScenarios.Scenarios, failOnDebug);
                __instance.MergeDefinitions();
                return false;
            }
        }

        /// <summary>Load and save the base game's deserialized definition builders in the temporary folder.</summary>
        [HarmonyPatch(typeof(MyDefinitionManager), "LoadData")]
        static class DiskDefinitionCache
        {
            static void Prefix(MyDefinitionManager __instance)
            {
                DefinitionCache.TryLoad(__instance);
            }

            static void Postfix(MyDefinitionManager __instance)
            {
                DefinitionCache.TrySave(__instance);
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
