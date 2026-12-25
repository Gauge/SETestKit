using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace SETestKit.Testing
{
    /// <summary>
    /// What another version of the game changed that this engine depends on, and a copy of the engine that runs without it.
    /// Reads assemblies without running them, so it works however much changed. Nothing here may use a type of the game.
    /// </summary>
    public static class Changes
    {
        /// <summary>
        /// Prints one line for each change. before: the Bin64 this engine was built with, now: another one. With a folder, it
        /// writes there this program as it can run on the other one: what uses something that is gone does nothing instead.
        /// </summary>
        public static int Print(string before, string now, string folder = null)
        {
            using (var old = new Game(before))
            using (var current = new Game(now))
            using (var engine = ModuleDefinition.ReadModule(typeof(Changes).Assembly.Location, new ReaderParameters { AssemblyResolver = old }))
            {
                foreach (string line in Wrappers(engine, old, current).Concat(Rewritten(engine, old, current)).Concat(Gone(engine, old, current)))
                    Console.WriteLine(line);
                if (folder == null)
                    return 0;
                Copy(AppContext.BaseDirectory, folder);
                engine.Write(Path.Combine(folder, engine.Name));
            }
            return 0;
        }

        static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
            foreach (string inside in Directory.GetDirectories(from))
                Copy(inside, Path.Combine(to, Path.GetFileName(inside)));
        }

        sealed class Game : DefaultAssemblyResolver
        {
            readonly string folder;
            readonly Dictionary<string, AssemblyDefinition> read = new Dictionary<string, AssemblyDefinition>();
            readonly Dictionary<TypeDefinition, HashSet<string>> methods = new Dictionary<TypeDefinition, HashSet<string>>();

            internal Game(string folder)
            {
                this.folder = folder;
                AddSearchDirectory(folder);
                AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location));
                AddSearchDirectory(AppContext.BaseDirectory);
            }

            internal bool Has(string assembly) { return File.Exists(Path.Combine(folder, assembly + ".dll")); }

            internal AssemblyDefinition Read(string assembly)
            {
                AssemblyDefinition found;
                if (!read.TryGetValue(assembly, out found))
                    read[assembly] = found = Has(assembly) ? AssemblyDefinition.ReadAssembly(Path.Combine(folder, assembly + ".dll"), new ReaderParameters { AssemblyResolver = this }) : null;
                return found;
            }

            internal HashSet<string> Methods(TypeDefinition type)
            {
                HashSet<string> found;
                if (!methods.TryGetValue(type, out found))
                    methods[type] = found = new HashSet<string>(type.Methods.Select(m => Full(m.ReturnType) + " " + Signature(m)));
                return found;
            }

            internal TypeDefinition Type(TypeReference wanted)
            {
                wanted = wanted.GetElementType();
                if (wanted.DeclaringType != null)
                    return Type(wanted.DeclaringType)?.NestedTypes.FirstOrDefault(t => t.Name == wanted.Name);
                return Type(wanted.Scope.Name, wanted.FullName);
            }

            internal TypeDefinition Type(string assembly, string name)
            {
                var found = Read(assembly.Replace(".dll", ""));
                return found == null ? null : found.MainModule.GetType(name) ?? found.MainModule.ExportedTypes.FirstOrDefault(t => t.FullName == name)?.Resolve();
            }
        }

        static readonly string[] Makers = { "Sandbox.", "SpaceEngineers.", "VRage", "HavokWrapper", "RecastDetourWrapper" };

        static bool OfGame(TypeReference type, Game game)
        {
            type = type.GetElementType();
            while (type.DeclaringType != null)
                type = type.DeclaringType;
            string assembly = type.Scope?.Name ?? "";
            return !(type is GenericParameter) && Makers.Any(m => assembly.StartsWith(m)) && game.Has(assembly.Replace(".dll", ""));
        }

        static string Signature(MethodReference method)
        {
            return method.Name + "(" + string.Join(",", method.Parameters.Select(p => Full(p.ParameterType))) + ")";
        }

        /// <summary>With type parameters by number: a use of a generic type does not know their names.</summary>
        static string Full(TypeReference type)
        {
            if (type is GenericParameter parameter)
                return (parameter.Type == GenericParameterType.Type ? "!" : "!!") + parameter.Position;
            if (type is GenericInstanceType generic)
                return generic.ElementType.FullName + "<" + string.Join(",", generic.GenericArguments.Select(Full)) + ">";
            if (type is TypeSpecification made)
                return Full(made.ElementType) + made.GetType().Name;
            return type.FullName;
        }

        static bool Has(Game game, MethodReference wanted)
        {
            string signature = Full(wanted.ReturnType) + " " + Signature(wanted);
            for (var type = game.Type(wanted.DeclaringType); type != null; type = Base(type, game))
                if (game.Methods(type).Contains(signature))
                    return true;
            return false;
        }

        static TypeDefinition Base(TypeDefinition type, Game game)
        {
            return type.BaseType == null ? null : OfGame(type.BaseType, game) ? game.Type(type.BaseType) : type.BaseType.Resolve();
        }

        static bool Has(Game game, FieldReference wanted)
        {
            return game.Type(wanted.DeclaringType)?.Fields.Any(f => f.Name == wanted.Name && Full(f.FieldType) == Full(wanted.FieldType)) ?? false;
        }

        static string Name(MemberReference member)
        {
            string type = (member.DeclaringType ?? member as TypeReference).GetElementType().Name;
            return member is TypeReference ? member.Name : type + "." + member.Name;
        }

        /// <summary>Members this engine uses that are no longer there, with the methods that use them, which now do without.</summary>
        static IEnumerable<string> Gone(ModuleDefinition engine, Game old, Game now)
        {
            var gone = new SortedDictionary<string, SortedSet<string>>();
            var looked = new Dictionary<string, string>();
            string Missing(MemberReference member)
            {
                var types = Parts(member as TypeReference ?? member.DeclaringType);
                if (member is GenericInstanceMethod made)
                    types = types.Concat(made.GenericArguments.SelectMany(Parts));
                var type = types.FirstOrDefault(part => OfGame(part, old) && now.Type(part) == null);
                if (type != null)
                    return Name(type);
                bool there = member is TypeReference || !OfGame(member.DeclaringType, old) || member.DeclaringType is ArrayType
                    || (member is FieldReference field ? Has(now, field) : Has(now, ((MethodReference)member).GetElementMethod()));
                return there ? null : Name(member);
            }
            bool Lost(MemberReference member, string user)
            {
                string name;
                if (!looked.TryGetValue(member.FullName, out name))
                    looked[member.FullName] = name = Missing(member);
                if (name == null)
                    return false;
                SortedSet<string> users;
                if (!gone.TryGetValue(name, out users))
                    gone[name] = users = new SortedSet<string>();
                users.Add(user);
                return true;
            }
            foreach (var type in engine.GetTypes())
            {
                if (type.BaseType != null)
                    Lost(type.BaseType, type.Name);
                foreach (var implemented in type.Interfaces.Where(i => Lost(i.InterfaceType, type.Name)).ToList())
                    type.Interfaces.Remove(implemented);
                foreach (var field in type.Fields.Where(f => Lost(f.FieldType, type.Name)))
                    field.FieldType = engine.TypeSystem.Object;
                foreach (var method in type.Methods.Where(m => m.HasBody))
                {
                    string user = type.Name + "." + method.Name;
                    foreach (var local in method.Body.Variables.Where(v => Lost(v.VariableType, user)))
                        local.VariableType = engine.TypeSystem.Object;
                    var uses = method.Body.Instructions.Where(i => i.Operand is MemberReference member && Lost(member, user)).ToList();
                    if (uses.Count == 0)
                        continue;
                    method.Body.SimplifyMacros();
                    foreach (var use in uses)
                        Without(method.Body, use, now, t => Parts(t).Any(part => OfGame(part, old) && now.Type(part) == null));
                    method.Body.OptimizeMacros();
                }
                foreach (var wanted in type.Interfaces.Select(i => i.InterfaceType).Where(i => OfGame(i, old)).SelectMany(i => All(i, now)).Distinct().ToList())
                    if (!Implements(type, wanted, now))
                    {
                        yield return "NEW in an interface: " + Name(wanted) + ", for " + type.Name;
                        type.Methods.Add(Nothing(engine, wanted));
                    }
            }
            foreach (var pair in gone)
                yield return "GONE " + pair.Key + ", used in " + string.Join(", ", pair.Value);
        }

        static IEnumerable<TypeReference> Parts(TypeReference type)
        {
            return type is GenericInstanceType generic ? generic.GenericArguments.SelectMany(Parts).Append(generic.ElementType)
                : type is TypeSpecification made ? Parts(made.ElementType) : new[] { type };
        }

        /// <summary>What a class with this interface has to implement.</summary>
        static IEnumerable<MethodDefinition> All(TypeReference wanted, Game game)
        {
            var type = game.Type(wanted);
            return type == null ? new MethodDefinition[0] : type.Methods.Where(m => m.IsAbstract).Concat(type.Interfaces.Where(i => OfGame(i.InterfaceType, game)).SelectMany(i => All(i.InterfaceType, game)));
        }

        static MethodDefinition Nothing(ModuleDefinition engine, MethodDefinition wanted)
        {
            var made = new MethodDefinition(wanted.DeclaringType.FullName + "." + wanted.Name, MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig
                | MethodAttributes.NewSlot, engine.ImportReference(wanted.ReturnType));
            foreach (var parameter in wanted.Parameters)
                made.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes, engine.ImportReference(parameter.ParameterType)));
            made.Overrides.Add(engine.ImportReference(wanted));
            made.Body.InitLocals = true;
            var il = made.Body.GetILProcessor();
            if (wanted.ReturnType.MetadataType != MetadataType.Void)
                il.Append(Default(made.Body, made.ReturnType));
            il.Emit(OpCodes.Ret);
            return made;
        }

        static Instruction Default(MethodBody body, TypeReference type)
        {
            body.InitLocals = true;
            body.Variables.Add(new VariableDefinition(type));
            return Instruction.Create(OpCodes.Ldloc, body.Variables[body.Variables.Count - 1]);
        }

        /// <summary>
        /// Takes out one use of a member that is gone. A method that only got more parameters is called with nothing for those;
        /// anything else does nothing and gives 0. What cannot be taken out makes the method that has it fail when called.
        /// </summary>
        static void Without(MethodBody body, Instruction use, Game now, Func<TypeReference, bool> lost)
        {
            var il = body.GetILProcessor();
            var last = use;
            void Add(Instruction next)
            {
                il.InsertAfter(last, next);
                last = next;
            }
            var method = use.Operand as MethodReference;
            var field = use.Operand as FieldReference;
            bool called = method != null && (use.OpCode == OpCodes.Call || use.OpCode == OpCodes.Callvirt);
            var longer = called && !(method is GenericInstanceMethod) ? Longer(method, now) : null;
            if (longer != null)
            {
                var call = Instruction.Create(use.OpCode, body.Method.Module.ImportReference(longer));
                use.OpCode = OpCodes.Nop;       // jumps to it stay right
                use.Operand = null;
                foreach (var extra in longer.Parameters.Skip(method.Parameters.Count))
                    Add(Default(body, body.Method.Module.ImportReference(extra.ParameterType)));
                Add(call);
                return;
            }
            int takes;
            TypeReference gives = null;
            if (called || method != null && use.OpCode == OpCodes.Newobj)
            {
                takes = method.Parameters.Count + (called && method.HasThis ? 1 : 0);
                gives = called ? method.ReturnType : method.DeclaringType;
            }
            else if (field != null && (use.OpCode == OpCodes.Ldsfld || use.OpCode == OpCodes.Ldfld))
            {
                takes = use.OpCode == OpCodes.Ldfld ? 1 : 0;
                gives = field.FieldType;
            }
            else if (field != null && (use.OpCode == OpCodes.Stsfld || use.OpCode == OpCodes.Stfld))
                takes = use.OpCode == OpCodes.Stfld ? 2 : 1;
            else
                return;
            if (gives != null && gives.ContainsGenericParameter)
                return;
            use.OpCode = OpCodes.Nop;
            use.Operand = null;
            while (takes-- > 0)
                Add(Instruction.Create(OpCodes.Pop));
            if (gives != null && gives.MetadataType != MetadataType.Void)
                Add(Default(body, lost(gives) ? body.Method.Module.TypeSystem.Object : gives));
        }

        static MethodDefinition Longer(MethodReference method, Game now)
        {
            var type = method.DeclaringType is GenericInstanceType ? null : now.Type(method.DeclaringType);
            var same = type?.Methods.Where(m => m.Name == method.Name && m.HasThis == method.HasThis && !m.HasGenericParameters && Full(m.ReturnType) == Full(method.ReturnType)
                && m.Parameters.Count > method.Parameters.Count && method.Parameters.Select(p => Full(p.ParameterType)).SequenceEqual(m.Parameters.Take(method.Parameters.Count).Select(p => Full(p.ParameterType)))).ToList();
            return same != null && same.Count == 1 ? same[0] : null;
        }

        static bool Implements(TypeDefinition type, MethodDefinition wanted, Game game)
        {
            for (var at = type; at != null; at = Base(at, game))
                if (at.Methods.Any(m => Signature(m) == Signature(wanted) || m.Overrides.Any(o => Signature(o) == Signature(wanted))))
                    return true;
            return false;
        }

        /// <summary>Native functions the game did not have before: they do nothing here until Physics has a method of that name.</summary>
        static IEnumerable<string> Wrappers(ModuleDefinition engine, Game old, Game now)
        {
            var mine = engine.Types.First(t => t.Name == "Physics").Methods.Where(m => m.IsPublic && m.IsStatic).GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First());
            foreach (string wrapper in Natives.Wrappers)
            {
                Dictionary<string, MethodDefinition> Calls(Game game) => (game.Read(wrapper)?.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.IsPInvokeImpl) ?? new MethodDefinition[0])
                    .GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First());
                var before = Calls(old);
                var after = Calls(now);
                foreach (var call in after.Values)
                {
                    MethodDefinition own;
                    if (!before.ContainsKey(call.Name))
                        yield return "NEW native function " + call.Name;
                    else if (Signature(before[call.Name]) != Signature(call))
                        yield return "CHANGED native function " + Signature(call) + (mine.TryGetValue(call.Name, out own) ? ", made by Physics." + own.Name : "");
                }
                foreach (string name in before.Keys.Where(n => mine.ContainsKey(n) && !after.ContainsKey(n)))
                    yield return "GONE native function " + name + ", made by Physics." + name;
            }
        }

        /// <summary>Methods this engine replaces or extends whose own code changed: what replaces them may be wrong now.</summary>
        static IEnumerable<string> Rewritten(ModuleDefinition engine, Game old, Game now)
        {
            foreach (var type in engine.GetTypes())
                foreach (var patch in type.CustomAttributes.Where(a => a.AttributeType.Name == "HarmonyPatch"))
                {
                    var arguments = patch.ConstructorArguments;
                    var target = arguments.Select(a => a.Value as TypeReference).FirstOrDefault(t => t != null);
                    string name = arguments.Select(a => a.Value as string).FirstOrDefault(t => t != null);
                    bool constructor = arguments.Any(a => a.Type.Name == "MethodType" && (int)a.Value == 3), getter = arguments.Any(a => a.Type.Name == "MethodType" && (int)a.Value == 1);
                    if (target == null || !OfGame(target, old))
                        continue;
                    name = constructor ? ".ctor" : getter ? "get_" + name : name;
                    var wanted = (arguments.Select(a => a.Value as CustomAttributeArgument[]).FirstOrDefault(v => v != null))?.Select(a => ((TypeReference)a.Value).FullName).ToList();
                    TypeReference Real(TypeReference type) => type is GenericParameter p && p.Type == GenericParameterType.Type && target is GenericInstanceType made ? made.GenericArguments[p.Position] : type;
                    MethodDefinition Method(Game game) => game.Type(target)?.Methods.FirstOrDefault(m => m.Name == name && (wanted == null || wanted.SequenceEqual(m.Parameters.Select(p => Real(p.ParameterType).FullName))));
                    var before = Method(old);
                    var after = Method(now);
                    if (after == null)
                        yield return "GONE " + target.Name + "." + name + ", patched by " + type.Name;
                    else if (before != null && Code(before) != Code(after))
                        yield return "REWRITTEN " + target.Name + "." + name + ", patched by " + type.Name;
                }
        }

        static string Code(MethodDefinition method)
        {
            var text = new StringBuilder(Signature(method));
            if (method.HasBody)
                foreach (var instruction in method.Body.Instructions)
                    text.Append('\n').Append(instruction.OpCode).Append(' ').Append(instruction.Operand is Instruction || instruction.Operand is Instruction[] ? "" : instruction.Operand?.ToString());
            return text.ToString();
        }
    }
}
