using System.Collections.Generic;
using HarmonyLib;
using VRage.Game;

namespace SETestKit.Testing
{
    /// <summary>Ends particle effects, as the game's renderer does once their time is over.</summary>
    [HarmonyPatch(typeof(MyParticleEffect), "Close")]
    internal static class Particles
    {
        static readonly Dictionary<uint, int> Age = new Dictionary<uint, int>();
        static readonly List<uint> Over = new List<uint>();

        static void Prefix(MyParticleEffect __instance, out uint __state) { __state = __instance.Id; }
        static void Postfix(uint __state) { Remove(__state); }

        /// <summary>Called every tick.</summary>
        internal static void Tick()
        {
            if (MyParticlesManager.InstanceCount == 0)
                return;
            foreach (MyParticleEffect effect in MyParticlesManager.Effects)
            {
                int age;
                Age.TryGetValue(effect.Id, out age);
                Age[effect.Id] = age + 1;
                float duration = effect.Data != null && effect.Data.DurationMin > effect.DurationMax
                    ? effect.Data.DurationMin : effect.DurationMax;
                if (effect.Autodelete && (effect.IsStopped || !effect.Loop && duration > 0f && age > duration * 60))
                    Over.Add(effect.Id);
            }
            Over.ForEach(Remove);
            Over.Clear();
        }

        static void Remove(uint id)
        {
            Age.Remove(id);
            MyParticlesManager.OnRemoved(id);
        }
    }
}
