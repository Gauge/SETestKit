using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Serialization;
using VRage.Game;
using VRage.Render.Particles;
using VRage.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Animations;
using Xunit;

namespace SETestKit.Testing.Tests;

public class ParticleCopyTests
{
    [Fact]
    public void TrimmedCopiesMatchAll268VanillaEffectsInGameDeserializer()
    {
        var kitRoot = FindKitRoot();
        var gameContent = FindGameContent(kitRoot);
        Assert.True(Directory.Exists(gameContent), $"Game Content folder not found at '{gameContent}'.");

        // Register game object builder XML serializers (same as engine boot) and transparent materials.
        VRage.ObjectBuilders.MyObjectBuilderType.RegisterFromAssembly(typeof(MyObjectBuilder_Definitions).Assembly);
        VRage.MyXmlSerializerManager.RegisterFromAssembly(typeof(MyObjectBuilder_Definitions).Assembly);
        RegisterTransparentMaterials(Path.Combine(gameContent, "Data", "TransparentMaterials.sbc"));

        var xmlSerializer = new XmlSerializer(typeof(MyObjectBuilder_Definitions));
        var originals = new List<MyObjectBuilder_ParticleEffect>();
        foreach (var file in new[] { "Particles_B.sbc", "Particles_Weather.sbc" })
        {
            var path = Path.Combine(gameContent, "Data", file);
            Assert.True(File.Exists(path), $"Missing vanilla particle file: {path}");
            using var fs = File.OpenRead(path);
            var defs = (MyObjectBuilder_Definitions)xmlSerializer.Deserialize(fs);
            Assert.NotNull(defs?.ParticleEffects);
            originals.AddRange(defs.ParticleEffects);
        }
        Assert.True(originals.Count >= 268, $"Expected >= 268 vanilla effects, got {originals.Count}");

        // Generate trimmed copies for all vanilla effects via setkit.particles.trim_effect_xml in one Python call.
        var trimmedPath = Path.Combine(Path.GetTempPath(), $"setk_trimmed_{Guid.NewGuid():N}.sbc");
        try
        {
            RunPythonTrimAll(kitRoot, gameContent, trimmedPath);

            MyObjectBuilder_Definitions trimmedDefs;
            using (var fs = File.OpenRead(trimmedPath))
                trimmedDefs = (MyObjectBuilder_Definitions)xmlSerializer.Deserialize(fs);
            Assert.NotNull(trimmedDefs?.ParticleEffects);
            Assert.Equal(originals.Count, trimmedDefs.ParticleEffects.Length);

            var diffs = new List<string>();
            int matched = 0;

            for (int i = 0; i < originals.Count; i++)
            {
                var origOb = originals[i];
                var copyOb = trimmedDefs.ParticleEffects[i];

                var origData = new MyParticleEffectData();
                MyParticleEffectDataSerializer.DeserializeFromObjectBuilder(origData, origOb);

                var copyData = new MyParticleEffectData();
                MyParticleEffectDataSerializer.DeserializeFromObjectBuilder(copyData, copyOb);

                var effDiffs = CompareEffects(origData, copyData);
                if (effDiffs.Count == 0)
                    matched++;
                else
                    diffs.Add($"{origData.Name}: " + string.Join("; ", effDiffs.Take(5)));
            }

            Assert.True(diffs.Count == 0,
                $"Matched {matched}/{originals.Count} effects; {diffs.Count} differed:\n" +
                string.Join("\n", diffs.Take(25)));
        }
        finally
        {
            if (File.Exists(trimmedPath))
                File.Delete(trimmedPath);
        }
    }

    private static List<string> CompareEffects(MyParticleEffectData a, MyParticleEffectData b)
    {
        var d = new List<string>();
        void CheckBool(string label, bool x, bool y) { if (x != y) d.Add($"{label} ({x} != {y})"); }
        void CheckFloat(string label, float x, float y) { if (!FloatEq(x, y)) d.Add($"{label} ({x} != {y})"); }
        void CheckInt(string label, long x, long y) { if (x != y) d.Add($"{label} ({x} != {y})"); }
        void CheckStr(string label, string x, string y) { if (x != y) d.Add($"{label} ('{x}' != '{y}')"); }
        void CheckVec3(string label, Vector3 x, Vector3 y)
        {
            if (!FloatEq(x.X, y.X) || !FloatEq(x.Y, y.Y) || !FloatEq(x.Z, y.Z))
                d.Add($"{label} ({x} != {y})");
        }
        void CheckVec4(string label, Vector4 x, Vector4 y)
        {
            if (!FloatEq(x.X, y.X) || !FloatEq(x.Y, y.Y) || !FloatEq(x.Z, y.Z) || !FloatEq(x.W, y.W))
                d.Add($"{label} ({x} != {y})");
        }

        CheckBool("Enabled", a.Enabled, b.Enabled);
        CheckBool("Loop", a.Loop, b.Loop);
        CheckFloat("DurationMin", a.DurationMin, b.DurationMin);
        CheckFloat("DurationMax", a.DurationMax, b.DurationMax);
        CheckFloat("DistanceMax", a.DistanceMax, b.DistanceMax);
        CheckFloat("Priority", a.Priority, b.Priority);

        var gensA = a.GetGenerations();
        var gensB = b.GetGenerations();
        CheckInt("Generations.Count", gensA.Count, gensB.Count);
        float[] sampleTimes = { 0f, 0.05f, 0.25f, 0.5f, 1f, 2.5f, 5f, 10f };

        for (int g = 0; g < Math.Min(gensA.Count, gensB.Count); g++)
        {
            var ga = gensA[g];
            var gb = gensB[g];
            string p = $"Gen[{g}:{ga.Name}]";
            CheckStr($"{p}.Name", ga.Name, gb.Name);
            CheckBool($"{p}.Enabled", ga.Enabled, gb.Enabled);
            CheckBool($"{p}.MotionInterpolation", ga.MotionInterpolation, gb.MotionInterpolation);
            CheckVec3($"{p}.Offset", ga.Offset.GetValue(), gb.Offset.GetValue());
            CheckFloat($"{p}.CameraBias", ga.CameraBias, gb.CameraBias);

            var dataA = new MyGPUEmitterData();
            var dataB = new MyGPUEmitterData();
            ga.FillDataComplete(ref dataA);
            gb.FillDataComplete(ref dataB);
            CheckFloat($"{p}.DistanceMaxSqr", dataA.DistanceMaxSqr, dataB.DistanceMaxSqr);
            CheckFloat($"{p}.GravityFactor", dataA.GravityFactor, dataB.GravityFactor);
            CheckStr($"{p}.AtlasTexture", dataA.AtlasTexture, dataB.AtlasTexture);
            CheckInt($"{p}.AtlasDim.X", dataA.AtlasDimension.X, dataB.AtlasDimension.X);
            CheckInt($"{p}.AtlasDim.Y", dataA.AtlasDimension.Y, dataB.AtlasDimension.Y);
            CheckInt($"{p}.AtlasFrameOffset", dataA.AtlasFrameOffset, dataB.AtlasFrameOffset);
            CheckInt($"{p}.AtlasFrameModulo", dataA.AtlasFrameModulo, dataB.AtlasFrameModulo);

            CompareFields(p, dataA.Data, dataB.Data, d);

            // Compare non-zero ParticlesPerFrame bursts exactly (0-valued keys emit 0 particles)
            var ppfA = NonZeroKeys(ga.ParticlesPerFrame);
            var ppfB = NonZeroKeys(gb.ParticlesPerFrame);
            CheckInt($"{p}.PPF.Count", ppfA.Count, ppfB.Count);
            for (int k = 0; k < Math.Min(ppfA.Count, ppfB.Count); k++)
            {
                CheckFloat($"{p}.PPF[{k}].Time", ppfA[k].t, ppfB[k].t);
                CheckFloat($"{p}.PPF[{k}].Val", ppfA[k].v, ppfB[k].v);
            }

            // Sample animated values and FillData across effect lifetime
            foreach (float t in sampleTimes)
            {
                ga.ParticlesPerSecond.GetInterpolatedValue(t, out float ppsA);
                gb.ParticlesPerSecond.GetInterpolatedValue(t, out float ppsB);
                CheckFloat($"{p}.PPS@{t}", ppsA, ppsB);

                ga.FillData(t, ref dataA);
                gb.FillData(t, ref dataB);
                CompareFields($"{p}@{t}", dataA.Data, dataB.Data, d);
                if (d.Count > 10) return d;
            }
        }

        var lightsA = a.GetParticleLights();
        var lightsB = b.GetParticleLights();
        CheckInt("Lights.Count", lightsA.Count, lightsB.Count);
        for (int l = 0; l < Math.Min(lightsA.Count, lightsB.Count); l++)
        {
            var la = lightsA[l];
            var lb = lightsB[l];
            string p = $"Light[{l}:{la.Name}]";
            CheckStr($"{p}.Name", la.Name, lb.Name);
            CheckBool($"{p}.Enabled", la.Enabled, lb.Enabled);
            CheckFloat($"{p}.GravityDisplacement", la.GravityDisplacement, lb.GravityDisplacement);
            CheckFloat($"{p}.Falloff", la.Falloff, lb.Falloff);
            CheckFloat($"{p}.VarianceTimeout", la.VarianceTimeout, lb.VarianceTimeout);

            foreach (float t in sampleTimes)
            {
                la.Position.GetInterpolatedValue(t, out Vector3 posA);
                lb.Position.GetInterpolatedValue(t, out Vector3 posB);
                CheckVec3($"{p}.Position@{t}", posA, posB);

                la.PositionVar.GetInterpolatedValue(t, out Vector3 pvA);
                lb.PositionVar.GetInterpolatedValue(t, out Vector3 pvB);
                CheckVec3($"{p}.PositionVar@{t}", pvA, pvB);

                la.Color.GetInterpolatedValue(t, out Vector4 cA);
                lb.Color.GetInterpolatedValue(t, out Vector4 cB);
                CheckVec4($"{p}.Color@{t}", cA, cB);

                la.ColorVar.GetInterpolatedValue(t, out float cvA);
                lb.ColorVar.GetInterpolatedValue(t, out float cvB);
                CheckFloat($"{p}.ColorVar@{t}", cvA, cvB);

                la.Range.GetInterpolatedValue(t, out float rA);
                lb.Range.GetInterpolatedValue(t, out float rB);
                CheckFloat($"{p}.Range@{t}", rA, rB);

                la.RangeVar.GetInterpolatedValue(t, out float rvA);
                lb.RangeVar.GetInterpolatedValue(t, out float rvB);
                CheckFloat($"{p}.RangeVar@{t}", rvA, rvB);

                la.Intensity.GetInterpolatedValue(t, out float iA);
                lb.Intensity.GetInterpolatedValue(t, out float iB);
                CheckFloat($"{p}.Intensity@{t}", iA, iB);

                la.IntensityVar.GetInterpolatedValue(t, out float ivA);
                lb.IntensityVar.GetInterpolatedValue(t, out float ivB);
                CheckFloat($"{p}.IntensityVar@{t}", ivA, ivB);
            }
        }
        return d;
    }

    private static List<(float t, float v)> NonZeroKeys(MyAnimatedPropertyFloat prop)
    {
        var list = new List<(float, float)>();
        for (int k = 0; k < prop.GetKeysCount(); k++)
        {
            prop.GetKey(k, out float t, out float v);
            if (MathF.Abs(v) > 1e-6f)
                list.Add((t, v));
        }
        return list;
    }

    private static readonly FieldInfo[] LayoutFields = typeof(MyGPUEmitterLayoutData)
        .GetFields(BindingFlags.Public | BindingFlags.Instance);

    private static bool IsConstantCurve(MyGPUEmitterLayoutData a, string keyFieldName)
    {
        return keyFieldName switch
        {
            "ColorKey1" or "ColorKey2" => Vec4Eq(a.Color0, a.Color1) && Vec4Eq(a.Color0, a.Color2) && Vec4Eq(a.Color0, a.Color3),
            "IntensityKey1" or "IntensityKey2" => FloatEq(a.Intensity0, a.Intensity1) && FloatEq(a.Intensity0, a.Intensity2) && FloatEq(a.Intensity0, a.Intensity3),
            "AccelerationKey1" or "AccelerationKey2" => FloatEq(a.Acceleration0, a.Acceleration1) && FloatEq(a.Acceleration0, a.Acceleration2) && FloatEq(a.Acceleration0, a.Acceleration3),
            "ParticleSizeKeys1" or "ParticleSizeKeys2" => FloatEq(a.ParticleSize0, a.ParticleSize1) && FloatEq(a.ParticleSize0, a.ParticleSize2) && FloatEq(a.ParticleSize0, a.ParticleSize3),
            "ParticleThicknessKeys1" or "ParticleThicknessKeys2" => FloatEq(a.ParticleThickness0, a.ParticleThickness1) && FloatEq(a.ParticleThickness0, a.ParticleThickness2) && FloatEq(a.ParticleThickness0, a.ParticleThickness3),
            "EmissivityKeys1" or "EmissivityKeys2" => FloatEq(a.Emissivity0, a.Emissivity1) && FloatEq(a.Emissivity0, a.Emissivity2) && FloatEq(a.Emissivity0, a.Emissivity3),
            _ => false
        };
    }

    private static bool Vec4Eq(Vector4 x, Vector4 y) =>
        FloatEq(x.X, y.X) && FloatEq(x.Y, y.Y) && FloatEq(x.Z, y.Z) && FloatEq(x.W, y.W);

    private static void CompareFields(string prefix, MyGPUEmitterLayoutData a, MyGPUEmitterLayoutData b, List<string> diffs)
    {
        object oa = a, ob = b;
        foreach (var f in LayoutFields)
        {
            if (IsConstantCurve(a, f.Name) && IsConstantCurve(b, f.Name))
                continue;
            var va = f.GetValue(oa);
            var vb = f.GetValue(ob);
            if (va is float fa && vb is float fb)
            {
                if (!FloatEq(fa, fb)) diffs.Add($"{prefix}.{f.Name} ({fa} != {fb})");
            }
            else if (va is Vector3 v3a && vb is Vector3 v3b)
            {
                if (!FloatEq(v3a.X, v3b.X) || !FloatEq(v3a.Y, v3b.Y) || !FloatEq(v3a.Z, v3b.Z))
                    diffs.Add($"{prefix}.{f.Name} ({v3a} != {v3b})");
            }
            else if (va is Vector4 v4a && vb is Vector4 v4b)
            {
                if (!Vec4Eq(v4a, v4b))
                    diffs.Add($"{prefix}.{f.Name} ({v4a} != {v4b})");
            }
            else if (!Equals(va, vb))
            {
                diffs.Add($"{prefix}.{f.Name} ({va} != {vb})");
            }
        }
    }

    private static bool FloatEq(float a, float b)
    {
        if (float.IsNaN(a) && float.IsNaN(b)) return true;
        float diff = MathF.Abs(a - b);
        return diff <= 1e-4f || diff <= 1e-4f * MathF.Max(MathF.Abs(a), MathF.Abs(b));
    }

    private static void RegisterTransparentMaterials(string sbcPath)
    {
        if (!File.Exists(sbcPath)) return;
        var xml = System.Xml.Linq.XDocument.Load(sbcPath);
        foreach (var tm in xml.Descendants().Where(e => e.Name.LocalName == "TransparentMaterial"))
        {
            var id = tm.Elements().FirstOrDefault(e => e.Name.LocalName == "Id");
            var sub = id?.Attribute("Subtype")?.Value ?? id?.Elements().FirstOrDefault(e => e.Name.LocalName == "SubtypeId")?.Value;
            var tex = tm.Elements().FirstOrDefault(e => e.Name.LocalName == "Texture")?.Value;
            if (!string.IsNullOrEmpty(sub) && !string.IsNullOrEmpty(tex))
            {
                MyTransparentMaterials.AddMaterial(new MyTransparentMaterial(
                    MyStringId.GetOrCompute(sub), MyTransparentMaterialTextureType.FileTexture,
                    tex, null, 0f, false, false, Vector4.One, Vector4.Zero, Vector4.Zero, Vector4.Zero,
                    false, false, false, 0f, 0f, 0f, 0f, false, null, 0f, 0f, 0f, 0f, 0f));
            }
        }
    }

    private static void RunPythonTrimAll(string kitRoot, string gameContent, string outPath)
    {
        var script =
            "import sys, xml.etree.ElementTree as ET\n" +
            "from pathlib import Path\n" +
            "sys.path.insert(0, sys.argv[1])\n" +
            "from setkit.particles import trim_effect_xml, _effect_subtype\n" +
            "gc = Path(sys.argv[2])\n" +
            "blocks = []\n" +
            "for fn in ('Particles_B.sbc', 'Particles_Weather.sbc'):\n" +
            "    root = ET.parse(gc / 'Data' / fn).getroot()\n" +
            "    for pe in root.findall('.//ParticleEffect'):\n" +
            "        xml_text, _ = trim_effect_xml(pe, _effect_subtype(pe))\n" +
            "        s = xml_text.index('<ParticleEffect>')\n" +
            "        e = xml_text.rindex('</ParticleEffect>') + len('</ParticleEffect>')\n" +
            "        blocks.append(xml_text[s:e])\n" +
            "out = '<?xml version=\"1.0\" encoding=\"utf-8\"?>\\n<Definitions xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\\n<ParticleEffects>\\n' + '\\n'.join(blocks) + '\\n</ParticleEffects>\\n</Definitions>\\n'\n" +
            "Path(sys.argv[3]).write_text(out, encoding='utf-8')\n";

        var py = OperatingSystem.IsWindows() ? "python" : "python3";
        var psi = new ProcessStartInfo(py)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(kitRoot);
        psi.ArgumentList.Add(gameContent);
        psi.ArgumentList.Add(outPath);
        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"Python trim script failed (exit {proc.ExitCode}): {stderr}");
    }

    private static string FindKitRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "setk")) && Directory.Exists(Path.Combine(dir.FullName, "setkit")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate SETestKit root above " + AppContext.BaseDirectory);
    }

    private static string FindGameContent(string kitRoot)
    {
        foreach (var env in new[] { "SETK_BIN64", "SE_BIN64", "SE_BIN" })
        {
            var v = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrEmpty(v) && Directory.Exists(v))
                return Path.GetFullPath(Path.Combine(v, "..", "Content"));
        }
        var localIni = Path.Combine(kitRoot, "local.ini");
        if (File.Exists(localIni))
        {
            foreach (var line in File.ReadAllLines(localIni))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("binarypath", StringComparison.OrdinalIgnoreCase) && trimmed.Contains('='))
                {
                    var val = trimmed.Split('=', 2)[1].Trim();
                    if (Directory.Exists(val))
                        return Path.GetFullPath(Path.Combine(val, "..", "Content"));
                }
            }
        }
        throw new InvalidOperationException("Could not locate Space Engineers Content directory.");
    }
}
