using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

/// <summary>For setk selftest: what a game update may do to the engine, done to a copy of the game.</summary>
static class Next
{
    internal static int Make(string game, string folder)
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(game);
        void Change(string assembly, Action<ModuleDefinition> change)
        {
            using (var read = AssemblyDefinition.ReadAssembly(Path.Combine(game, assembly), new ReaderParameters { AssemblyResolver = resolver }))
            {
                change(read.MainModule);
                read.Write(Path.Combine(folder, assembly));
            }
        }
        Change("Sandbox.Game.dll", module =>
        {
            foreach (var use in module.GetMemberReferences().Where(m => m.Name == "GeneratedTextures" && m.DeclaringType.Name == "MyAPIGateway"))
                use.Name += "2";
            module.GetType("Sandbox.Game.World.MySession").Methods.First(m => m.Name == "PreloadModels").Name += "2";                      // patched
            module.GetType("Sandbox.Engine.Utils.MyFakes").Fields.First(f => f.Name == "ENABLE_PRELOAD_DEFINITIONS").Name += "2";     // set when starting
            var old = module.GetType("Sandbox.Game.World.MySession").Methods.First(m => m.Name == "Unload" && !m.HasParameters);            // gets a parameter
            var longer = new MethodDefinition("Unload", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Void);
            longer.Parameters.Add(new ParameterDefinition("why", ParameterAttributes.None, module.TypeSystem.String));
            longer.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            longer.Body.Instructions.Add(Instruction.Create(OpCodes.Call, old));
            longer.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            old.DeclaringType.Methods.Add(longer);
            old.Name += "2";
        });
        Change("Sandbox.Common.dll", module => module.GetType("Sandbox.ModAPI.MyAPIGateway").Fields.First(f => f.Name == "GeneratedTextures").Name += "2");     // used by the bridge
        Change("VRage.dll", module =>
        {
            module.GetTypes().First(t => t.Name == "IVRageInput2").Methods.Add(new MethodDefinition("Rumble", MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot, module.TypeSystem.Int32));
        });
        return 0;
    }
}
