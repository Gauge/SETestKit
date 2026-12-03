using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Audio;
using VRage.Collections;
using VRage;
using VRage.Data.Audio;
using VRage.FileSystem;
using VRage.Game.Entity;
using VRage.Utils;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>
    /// The game's sounds, without a speaker: a sound that the player would hear plays for as long as its files last.
    /// Scripts wait for sounds to end, and tests ask what could be heard.
    /// </summary>
    internal sealed class Sounds : MyNullAudio, IMyAudio
    {
        const int Heard = 60;       // ticks for which a sound that has ended is still reported

        internal static Sounds Static;

        readonly Dictionary<MyCueId, MySoundData> cues = new Dictionary<MyCueId, MySoundData>(MyCueId.Comparer);
        readonly Dictionary<string, Wave> waves = new Dictionary<string, Wave>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<MyStringHash, MyAudioEffect> effects = new Dictionary<MyStringHash, MyAudioEffect>(MyStringHash.Comparer);
        readonly List<Voice> voices = new List<Voice>();

        internal Sounds()
        {
            Static = this;
        }

        Dictionary<MyCueId, MySoundData>.ValueCollection IMyAudio.CueDefinitions => cues.Values;

        void IMyAudio.ReloadData(ListReader<MySoundData> sounds, ListReader<MyAudioEffect> changes)
        {
            lock (voices)
            {
                voices.Clear();
                waves.Clear();
                cues.Clear();
                effects.Clear();
                foreach (MySoundData sound in sounds)
                    cues[new MyCueId(sound.SubtypeId)] = sound;
                foreach (MyAudioEffect effect in changes)
                    effects[effect.EffectId] = effect;
            }
            if (MySession.Static != null && MySession.Static.IsUnloading)
                return;
            // The game reads all files here. Its own are fine, and a mod's are the ones with a full path.
            foreach (MySoundData sound in sounds)
                foreach (MyAudioWave wave in sound.Waves ?? new List<MyAudioWave>())
                    foreach (string file in new[] { wave.Start, wave.Loop, wave.End })
                        if (!string.IsNullOrEmpty(file) && Path.IsPathRooted(file))
                            Check(sound, wave, file);
        }

        void Check(MySoundData sound, MyAudioWave wave, string file)
        {
            string error = null;
            try
            {
                Wave read = Read(file);
                if (read == null)
                    error = "Unable to find audio file: '" + sound.SubtypeId + "', '" + file + "'";
                else if (wave.Type == MySoundDimensions.D3 && read.Channels != 1)
                    error = "3D sound '" + sound.SubtypeId + "', '" + file + "' must be in mono, got " + read.Channels + " channels";
            }
            catch (Exception e)
            {
                error = "Unable to load audio file: '" + sound.SubtypeId + "', '" + file + "': " + e.Message;
            }
            if (error != null)
                MyAudioExtensions.OnSoundError(sound, error);
        }

        MySoundData IMyAudio.GetCue(MyCueId cue)
        {
            MySoundData sound;
            return cue.Hash != MyStringHash.NullOrEmpty && cues.TryGetValue(cue, out sound) ? sound : null;
        }

        bool IMyAudio.IsLoopable(MyCueId cue)
        {
            return ((IMyAudio)this).GetCue(cue)?.Loopable ?? false;
        }

        bool IMyAudio.SourceIsCloseEnoughToPlaySound(Vector3 position, MyCueId cue, float? customMaxDistance)
        {
            MySoundData sound = ((IMyAudio)this).GetCue(cue);
            if (sound == null)
                return false;
            float reach = customMaxDistance > 0 ? customMaxDistance.Value : sound.UpdateDistance > 0 ? sound.UpdateDistance : sound.MaxDistance;
            return position.LengthSquared() <= reach * reach;
        }

        IMySourceVoice IMyAudio.PlaySound(MyCueId cue, IMy3DSoundEmitter source, MySoundDimensions type, bool skipIntro, bool skipToEnd)
        {
            IMySourceVoice voice = ((IMyAudio)this).GetSound(cue, source, type);
            voice?.Start(skipIntro, skipToEnd);
            return voice;
        }

        IMySourceVoice IMyAudio.PlayMusicCue(MyCueId cue, bool overrideMusicAllowed)
        {
            return ((IMyAudio)this).PlaySound(cue);
        }

        IMySourceVoice IMyAudio.GetSound(MyCueId cue, IMy3DSoundEmitter source, MySoundDimensions type)
        {
            MySoundData sound = ((IMyAudio)this).GetCue(cue);
            MyAudioWave wave = sound?.Waves?.FirstOrDefault(w => w.Type == type);
            if (wave == null && sound?.Waves != null && (type == MySoundDimensions.D2 || source != null && source.Force3D))
                wave = sound.Waves.FirstOrDefault();
            if (wave == null || Length(wave.Start) + Length(wave.Loop) == 0)
                return null;
            return new Voice(this, cue, sound, wave, source);
        }

        IMyAudioEffect IMyAudio.ApplyEffect(IMySourceVoice input, MyStringHash name, MyCueId[] more, float? duration, bool music)
        {
            MyAudioEffect effect;
            if (!effects.TryGetValue(name, out effect))
                return null;
            var sounds = new List<IMySourceVoice> { input };
            foreach (MyCueId cue in more ?? new MyCueId[0])
            {
                IMySourceVoice voice = ((IMyAudio)this).PlaySound(cue);
                if (voice != null)
                    sounds.Add(voice);
            }
            float longest = effect.SoundsEffects.Select(e => e.Sum(part => part.Duration)).Append(1).Max();
            for (int i = 0; i < sounds.Count && i < effect.SoundsEffects.Count; i++)
                if (effect.SoundsEffects[i].Any(part => part.StopAfter))
                    (sounds[i] as Voice)?.StopIn(effect.SoundsEffects[i].Sum(part => part.Duration) * (duration ?? longest) / longest / 1000);
            return new Effect { OutputSound = effect.ResultEmitterIdx < sounds.Count ? sounds[effect.ResultEmitterIdx] : null };
        }

        sealed class Effect : IMyAudioEffect
        {
            public bool AutoUpdate { get; set; }
            public IMySourceVoice OutputSound { get; internal set; }
            public bool Finished => OutputSound == null || !OutputSound.IsPlaying;
            public void Update(int milliseconds) { }
            public void SetPosition(float milliseconds) { }
            public void SetPositionRelative(float position) { }
        }

        void IMyAudio.StopUpdatingAll3DCues()
        {
            lock (voices)
                voices.Clear();
        }

        /// <summary>What the player hears, or heard in the last second.</summary>
        /// <param name="from">only sounds of this entity and what is on it</param>
        internal IEnumerable<string> Playing(MyEntity from)
        {
            lock (voices)
                return voices.Where(v => from == null || IsOn(v.Source, from)).Select(v => v.CueEnum.ToString()).ToList();
        }

        static bool IsOn(IMy3DSoundEmitter source, MyEntity on)
        {
            for (MyEntity entity = (source as MyEntity3DSoundEmitter)?.Entity; entity != null; entity = entity.Parent)
                if (entity == on)
                    return true;
            return false;
        }

        internal void Tick()
        {
            List<Voice> ended = null;
            lock (voices)
                for (int i = voices.Count - 1; i >= 0; i--)
                {
                    Voice voice = voices[i];
                    if (voice.Tick())
                        (ended = ended ?? new List<Voice>()).Add(voice);
                    if (voice.Silent > Heard)
                        voices.RemoveAt(i);
                }
            if (ended != null)
                foreach (Voice voice in ended)
                    voice.StoppedPlaying?.Invoke(voice);
        }

        double Length(string file)
        {
            if (string.IsNullOrEmpty(file))
                return 0;
            try
            {
                return Read(file)?.Seconds ?? 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        sealed class Wave
        {
            internal int Channels;
            internal double Seconds;
        }

        /// <summary>The head of a .wav or .xwm file, or null when there is no such file.</summary>
        Wave Read(string name)
        {
            lock (waves)
            {
                Wave wave;
                if (waves.TryGetValue(name, out wave))
                    return wave;
                string file = Path.IsPathRooted(name) ? name : Path.Combine(MyFileSystem.ContentPath, "Audio", name);
                if (!MyFileSystem.FileExists(file))
                    file = Path.ChangeExtension(file, ".wav");
                if (MyFileSystem.FileExists(file))
                    using (var reader = new BinaryReader(MyFileSystem.OpenRead(file)))
                        wave = Head(reader);
                return waves[name] = wave;
            }
        }

        static Wave Head(BinaryReader reader)
        {
            Stream stream = reader.BaseStream;
            if (Name(reader) != "RIFF")
                throw new InvalidDataException("not a .wav or .xwm file");
            reader.ReadInt32();
            Name(reader);
            var wave = new Wave();
            int rate = 1, bytes = 1;
            while (stream.Position + 8 <= stream.Length)
            {
                string chunk = Name(reader);
                long size = reader.ReadUInt32(), next = stream.Position + size + size % 2;
                if (chunk == "fmt ")
                {
                    reader.ReadInt16();
                    wave.Channels = reader.ReadInt16();
                    rate = Math.Max(1, reader.ReadInt32());
                    bytes = Math.Max(1, reader.ReadInt32());
                }
                else if (chunk == "dpds" && size >= 4)      // an .xwm file: how many bytes it has when unpacked, so far
                {
                    stream.Position += size - 4;
                    wave.Seconds = reader.ReadUInt32() / (2.0 * rate * Math.Max(1, wave.Channels));
                }
                else if (chunk == "data" && wave.Seconds == 0)
                    wave.Seconds = Math.Min(size, stream.Length - stream.Position) / (double)bytes;
                stream.Position = Math.Min(next, stream.Length);
            }
            return wave;
        }

        static string Name(BinaryReader reader)
        {
            return Encoding.ASCII.GetString(reader.ReadBytes(4));
        }

        sealed class Voice : IMySourceVoice
        {
            readonly Sounds owner;
            readonly MyAudioWave wave;
            internal readonly IMy3DSoundEmitter Source;
            internal int Silent;
            double left;

            internal Voice(Sounds owner, MyCueId cue, MySoundData sound, MyAudioWave wave, IMy3DSoundEmitter source)
            {
                this.owner = owner;
                this.wave = wave;
                Source = source;
                CueEnum = cue;
                IsLoopable = sound.Loopable;
                Volume = source?.CustomVolume ?? sound.Volume;
            }

            public bool IsValid => true;
            public Action<IMySourceVoice> StoppedPlaying { get; set; }
            public bool IsPlaying { get; private set; }
            public float FrequencyRatio { get; set; } = 1;
            public bool IsLoopable { get; }
            public MyCueId CueEnum { get; }
            public bool IsBuffered => false;
            public bool IsPaused { get; private set; }
            public float Volume { get; private set; }
            public float VolumeMultiplier { get; set; } = 1;

            public void Start(bool skipIntro, bool skipToEnd = false)
            {
                double start = owner.Length(wave.Start), loop = owner.Length(wave.Loop), end = owner.Length(wave.End);
                if (!IsLoopable)
                    left = start > 0 ? start : loop;
                else if (skipToEnd)
                    left = end;
                else
                    left = loop > 0 ? double.PositiveInfinity : (skipIntro ? 0 : start) + end;
                if (left <= 0)
                    return;
                IsPlaying = true;
                lock (owner.voices)
                    owner.voices.Add(this);
            }

            /// <summary>True when it has just ended.</summary>
            internal bool Tick()
            {
                if (!IsPlaying)
                {
                    Silent++;
                    return false;
                }
                if (IsPaused)
                    return false;
                left -= 1 / 60.0;
                return !(IsPlaying = left > 0);
            }

            public void Stop(bool force = false)
            {
                left = 0;
                IsPaused = false;
            }

            internal void StopIn(double seconds) { left = Math.Min(left, seconds); }
            public void Pause() { IsPaused = true; }
            public void Resume() { IsPaused = false; }
            public void SetVolume(float value) { Volume = value; }
            public void Destroy() { Stop(true); }
            public void StartBuffered() { }
            public void SubmitBuffer(byte[] buffer) { }
        }
    }
}
