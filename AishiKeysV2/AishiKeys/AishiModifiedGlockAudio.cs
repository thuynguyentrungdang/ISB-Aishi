using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace AishiKeys
{
    internal static class AishiModifiedGlockAudio
    {
        private static readonly FieldInfo PlayerBridge = AccessTools.Field(typeof(BaseSoundPlayer), "playersBridge");
        private static readonly FieldInfo LoopLength = AccessTools.Field(typeof(WeaponSoundPlayer), "_firingLoopLength");
        private static readonly Dictionary<int, (SoundBank Body, SoundBank Tail)> Banks = new Dictionary<int, (SoundBank, SoundBank)>();
        private static readonly Dictionary<string, AudioClip> Clips = new Dictionary<string, AudioClip>(StringComparer.Ordinal);
        private static readonly HashSet<int> CustomBanks = new HashSet<int>();

        internal static void Enable()
        {
            var harmony = new Harmony("com.samc137.aishi.modified-glock-audio");
            var postfix = new HarmonyMethod(typeof(AishiModifiedGlockAudio), nameof(Apply));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WeaponSoundPlayer), nameof(WeaponSoundPlayer.Init), new[] { typeof(BifacialTransform) }), postfix: postfix);
            harmony.Patch(AccessTools.DeclaredPropertySetter(typeof(WeaponSoundPlayer), nameof(WeaponSoundPlayer.IsSilenced)), postfix: postfix);
        }

        private static void Apply(WeaponSoundPlayer __instance)
        {
            if (ReferenceEquals(__instance, null))
                return;

            var bridge = PlayerBridge.GetValue(__instance) as BaseSoundPlayer.IObserverToPlayerBridge;
            var item = bridge?.Weapon?.Item;
            if (item == null)
                return;

            string templateId = item.TemplateId;
            if (!string.Equals(templateId, "447e27d346ba557fbca8ed64", StringComparison.Ordinal) &&
                !string.Equals(templateId, "c4c0c495808a57d29d8e0496", StringComparison.Ordinal))
                return;

            if (__instance.BodySilenced == null) return;
            var bankId = __instance.BodySilenced.GetInstanceID();
            if (!CustomBanks.Contains(bankId))
            {
                if (!Banks.TryGetValue(bankId, out var banks))
                {
                    banks = (CreateBank(__instance.BodySilenced, "loop"), CreateBank(__instance.BodySilenced, "tail"));
                    Banks.Add(bankId, banks);
                    CustomBanks.Add(banks.Body.GetInstanceID());
                }
                __instance.BodySilenced = banks.Body;
                __instance.TailSilenced = banks.Tail;
            }
            __instance.Non_auto = false;
            LoopLength.SetValue(__instance, __instance.IsSilenced ? __instance.BodySilenced.ClipLength : __instance.Body.ClipLength);
        }

        private static SoundBank CreateBank(SoundBank source, string suffix)
        {
            var bank = UnityEngine.Object.Instantiate(source);
            bank.name = "Aishi Modified Glock suppressed " + suffix;
            var environments = new EnvironmentVariety[source.Environments.Length];
            float length = 0;
            for (int e = 0; e < environments.Length; e++)
            {
                var original = source.Environments[e].Clips;
                var distances = new DistanceVarity[original.Length];
                for (int d = 0; d < distances.Length; d++)
                {
                    var originalClips = original[d].Clips;
                    var clips = new AudioClip[originalClips.Length];
                    for (int c = 0; c < clips.Length; c++)
                    {
                        if (originalClips[c] == null) continue;
                        clips[c] = LoadClip(originalClips[c].name + "." + suffix);
                        length = Mathf.Max(length, clips[c].length);
                    }
                    distances[d] = new DistanceVarity { Clips = clips };
                }
                environments[e] = new EnvironmentVariety { Clips = distances };
            }
            bank.Environments = environments;
            bank.CustomLength = suffix == "loop" ? 0.8f : length;
            UnityEngine.Object.DontDestroyOnLoad(bank);
            return bank;
        }

        private static AudioClip LoadClip(string name)
        {
            if (Clips.TryGetValue(name, out var existing)) return existing;
            using var stream = typeof(AishiModifiedGlockAudio).Assembly.GetManifestResourceStream("Aishi.GlockSuppressed." + name + ".wav");
            if (stream == null) throw new InvalidDataException("Missing Modified Glock audio: " + name);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt32() != 0x46464952) throw new InvalidDataException("Invalid Modified Glock audio.");
            reader.ReadUInt32();
            if (reader.ReadUInt32() != 0x45564157) throw new InvalidDataException("Invalid Modified Glock WAV.");
            int channels = 0, rate = 0;
            byte[] data = null;
            while (stream.Position + 8 <= stream.Length)
            {
                var chunk = reader.ReadUInt32();
                var size = reader.ReadUInt32();
                var next = stream.Position + size + (size & 1);
                if (chunk == 0x20746d66)
                {
                    if (reader.ReadUInt16() != 1) throw new InvalidDataException("Modified Glock audio must use PCM.");
                    channels = reader.ReadUInt16();
                    rate = reader.ReadInt32();
                    reader.ReadUInt32();
                    reader.ReadUInt16();
                    if (reader.ReadUInt16() != 16) throw new InvalidDataException("Modified Glock audio must use 16-bit PCM.");
                }
                else if (chunk == 0x61746164) data = reader.ReadBytes(checked((int)size));
                stream.Position = next;
            }
            if (channels < 1 || rate < 1 || data == null || data.Length % (channels * 2) != 0) throw new InvalidDataException("Incomplete Modified Glock audio.");
            var samples = new float[data.Length / 2];
            for (int i = 0; i < samples.Length; i++) samples[i] = (short)(data[i * 2] | (data[i * 2 + 1] << 8)) / 32768f;
            var clip = AudioClip.Create(name, samples.Length / channels, channels, rate, false);
            if (!clip.SetData(samples, 0)) throw new InvalidDataException("Could not initialize Modified Glock audio.");
            UnityEngine.Object.DontDestroyOnLoad(clip);
            Clips.Add(name, clip);
            return clip;
        }
    }
}
