using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MethodBody = Mono.Cecil.Cil.MethodBody;

namespace SETestKit.Testing
{
    /// <summary>
    /// The game reaches native code through two thin assemblies, HavokWrapper and VRage.NativeWrapper. This makes local
    /// copies of them, from this machine's own game, in which every native call goes to C# instead:
    ///   1. to the method of the same name in Physics, if there is one;
    ///   2. X_Create, X_Clone: a new block of zeroed memory;
    ///   3. X_SetY(object, value) and X_GetY(object): the value is remembered;
    ///   4. anything else: nothing happens, the result is 0.
    /// </summary>
    internal static class Natives
    {
        static readonly string[] Wrappers = { "HavokWrapper", "VRage.NativeWrapper", "RecastDetourWrapper" };
        static string game, copies;

        [ModuleInitializer]
        internal static void Start()
        {
            AssemblyLoadContext.Default.Resolving += (context, name) => Find(context, name);
        }

        internal static string Game
        {
            get
            {
                if (game == null)
                    game = AppDomain.CurrentDomain.GetAssemblies().SelectMany(Metadata).FirstOrDefault(Directory.Exists) ?? Environment.GetEnvironmentVariable("SETK_BIN64");
                if (game == null)
                    throw new InvalidOperationException("Space Engineers not found: import SETestKit/testing/SETestKit.props, or set SETK_BIN64.");
                return game;
            }
        }

        static IEnumerable<string> Metadata(Assembly assembly)
        {
            if (assembly.IsDynamic)
                return new string[0];
            return assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Where(a => a.Key == "SetkGameBin").Select(a => a.Value);
        }

        static Assembly Find(AssemblyLoadContext context, AssemblyName name)
        {
            string file = Path.Combine(Wrappers.Contains(name.Name) ? Copies() : Game, name.Name + ".dll");
            return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        }

        /// <summary>Where the copies are. They are made again when the game or this library changed.</summary>
        static string Copies()
        {
            if (copies != null)
                return copies;
            var sources = Wrappers.Select(w => Path.Combine(Game, w + ".dll")).Append(typeof(Natives).Assembly.Location);
            string stamp = string.Join("-", sources.Select(f => new FileInfo(f)).Select(f => f.Length.ToString("x") + (f.LastWriteTimeUtc.Ticks / 10000000).ToString("x")));
            string folder = Path.Combine(Path.GetTempPath(), "setk-engine-" + Environment.UserName, stamp);
            if (!Directory.Exists(folder))
            {
                string making = folder + "." + Environment.ProcessId;
                Directory.CreateDirectory(making);
                foreach (string wrapper in Wrappers)
                    Copy(Path.Combine(Game, wrapper + ".dll"), Path.Combine(making, wrapper + ".dll"));
                try { Directory.Move(making, folder); }
                catch (IOException) { Directory.Delete(making, true); }     // another test process was faster
            }
            return copies = folder;
        }

        static void Copy(string source, string target)
        {
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Game);
            using (var assembly = AssemblyDefinition.ReadAssembly(source, new ReaderParameters { AssemblyResolver = resolver }))
            {
                var mine = typeof(Physics).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly).ToDictionary(m => m.Name);
                foreach (var method in assembly.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.IsPInvokeImpl).ToList())
                {
                    method.PInvokeInfo = null;
                    method.IsPInvokeImpl = false;
                    method.ImplAttributes = Mono.Cecil.MethodImplAttributes.IL | Mono.Cecil.MethodImplAttributes.Managed;
                    method.Body = new MethodBody(method) { InitLocals = true };
                    Write(assembly.MainModule, method, mine);
                }
                assembly.Write(target);
            }
        }

        static void Write(ModuleDefinition module, MethodDefinition method, Dictionary<string, MethodInfo> mine)
        {
            var il = method.Body.GetILProcessor();
            MethodInfo own;
            if (mine.TryGetValue(method.Name, out own))
            {
                var wanted = own.GetParameters();
                if (wanted.Length != method.Parameters.Count)
                    throw new InvalidOperationException("Physics." + method.Name + " takes " + wanted.Length + " parameters, the game's has " + method.Parameters.Count);
                for (int i = 0; i < wanted.Length; i++)
                {
                    var given = method.Parameters[i].ParameterType;
                    bool address = wanted[i].ParameterType == typeof(IntPtr) && given.MetadataType != MetadataType.IntPtr;
                    il.Emit(address && !given.IsByReference && !given.IsPointer ? OpCodes.Ldarga : OpCodes.Ldarg, method.Parameters[i]);
                    if (address)
                        il.Emit(OpCodes.Conv_U);
                }
                il.Emit(OpCodes.Call, module.ImportReference(own));
            }
            else if (method.ReturnType.MetadataType != MetadataType.Void || method.Name.Contains("_Set"))
                Guess(module, method, il);
            il.Emit(OpCodes.Ret);
        }

        static void Guess(ModuleDefinition module, MethodDefinition method, ILProcessor il)
        {
            string name = method.Name.Substring(method.Name.IndexOf('_') + 1);
            bool pointer = method.ReturnType.MetadataType == MetadataType.IntPtr;
            bool first = method.Parameters.Count > 0 && method.Parameters[0].ParameterType.MetadataType == MetadataType.IntPtr;
            var store = typeof(Memory);
            if (pointer && (name.StartsWith("Create") || name.StartsWith("Clone")))
                il.Emit(OpCodes.Call, module.ImportReference(store.GetMethod("New")));
            else if (first && method.Parameters.Count == 2 && name.StartsWith("Set") && Simple(method.Parameters[1].ParameterType) && method.ReturnType.MetadataType == MetadataType.Void)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldstr, name.Substring(3));
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, Of(module, store.GetMethod("Set"), method.Parameters[1].ParameterType));
            }
            else if (first && method.Parameters.Count == 1 && (name.StartsWith("Get") || name.StartsWith("Is")) && Simple(method.ReturnType))
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldstr, name.StartsWith("Get") ? name.Substring(3) : name);
                il.Emit(OpCodes.Call, Of(module, store.GetMethod("Get"), method.ReturnType));
            }
            else if (method.ReturnType.MetadataType != MetadataType.Void)
            {
                var zero = new VariableDefinition(method.ReturnType);
                method.Body.Variables.Add(zero);
                il.Emit(OpCodes.Ldloc, zero);
            }
        }

        static MethodReference Of(ModuleDefinition module, MethodInfo open, TypeReference type)
        {
            var closed = new GenericInstanceMethod(module.ImportReference(open));
            closed.GenericArguments.Add(type);
            return closed;
        }

        static bool Simple(TypeReference type)
        {
            return !type.IsByReference && !type.IsPointer && !type.IsArray && type.MetadataType != MetadataType.String && type.MetadataType != MetadataType.Class;
        }
    }
}
