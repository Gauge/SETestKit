using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

/// <summary>For setk selftest: what a game update may do to the engine, done to a copy of the game.</summary>
static class Next
{
    internal static int Make(string game, string folder, string mode = null)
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
        if (mode == "subtle")
        {
            // A game update that builds and passes every scenario, but rewrites a patched method's body
            // and removes an entry from the ModAPI script whitelist.
            Change("Sandbox.Game.dll", module =>
            {
                var method = module.GetType("SpaceEngineers.Game.World.MySpaceRespawnComponent")?.Methods.FirstOrDefault(m => m.Name == "OnLocalRespawnRequest")
                    ?? module.GetType("Sandbox.Game.World.MySession").Methods.First(m => m.Name == "PreloadModels");
                method.Body.GetILProcessor().InsertBefore(method.Body.Instructions[0], Instruction.Create(OpCodes.Nop));
            });
            Change("SpaceEngineers.Game.dll", module =>
            {
                var method = module.GetType("SpaceEngineers.Game.MySpaceGameDefaultIlChecker").Methods.First(m => m.Name == "AllowSandboxNamespaces");
                var il = method.Body.Instructions;
                for (int i = 0; i < il.Count; i++)
                {
                    if (il[i].OpCode == OpCodes.Ldtoken && il[i].Operand is TypeReference tr && tr.Name == "MyExplosionFlags")
                    {
                        for (int j = i - 1; j >= Math.Max(0, i - 10); j--)
                        {
                            if (il[j].OpCode == OpCodes.Ldc_I4_1 && j + 1 < il.Count && il[j + 1].OpCode == OpCodes.Ldc_I4_1)
                            {
                                il[j].OpCode = OpCodes.Ldc_I4_2;    // MyWhitelistTarget.ModApi (1) -> Ingame (2) (removed from ModAPI whitelist)
                                break;
                            }
                        }
                        break;
                    }
                }
            });
            return 0;
        }
        Change("Sandbox.Game.dll", module =>
        {
            foreach (var use in module.GetMemberReferences().Where(m => m.Name == "GeneratedTextures" && m.DeclaringType.Name == "MyAPIGateway"))
                use.Name += "2";
            module.GetType("Sandbox.Game.World.MySession").Methods.First(m => m.Name == "PreloadModels").Name += "2";                      // patched
            module.GetType("Sandbox.Engine.Utils.MyFakes").Fields.First(f => f.Name == "ENABLE_PRELOAD_DEFINITIONS").Name += "2";     // set when starting
            module.GetType("Sandbox.Engine.Platform.Game").Fields.First(f => f.Name == "m_targetMs").Name += "2";                      // looked up by string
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
