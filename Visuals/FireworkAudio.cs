using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using SailwindCoop.ModBridge;
using SailwindNewYearFireworks.Core;
using UnityEngine;
using UnityEngine.Audio;

namespace SailwindNewYearFireworks.Visuals
{
    /// <summary>
    /// 3D pyrotechnic audio manager with embedded hybrid CC0 real firework recordings
    /// (two curated variations per launch/whistle/burst/crackle stage plus a seamless fuse loop),
    /// automatic procedural 22050 Hz fallback, speed-of-sound delay, and Sailwind world SFX mixer routing.
    /// </summary>
    public static class FireworkAudio
    {
        private const int SampleRate = 22050;
        private const float SpeedOfSoundMetersPerSec = 343.0f;
        private const float MaxAcousticDelaySeconds = 2.20f;
        public const int MaxConcurrentOneShots = 24;

        public const string ResFuseSizzle = "SailwindNewYearFireworks.Assets.Audio.fuse_sizzle.wav";
        public const string ResMortarThumpA = "SailwindNewYearFireworks.Assets.Audio.mortar_thump_a.wav";
        public const string ResMortarThumpB = "SailwindNewYearFireworks.Assets.Audio.mortar_thump_b.wav";
        public const string ResRocketWhistleA = "SailwindNewYearFireworks.Assets.Audio.rocket_whistle_a.wav";
        public const string ResRocketWhistleB = "SailwindNewYearFireworks.Assets.Audio.rocket_whistle_b.wav";
        public const string ResBurstBoomA = "SailwindNewYearFireworks.Assets.Audio.burst_boom_a.wav";
        public const string ResBurstBoomB = "SailwindNewYearFireworks.Assets.Audio.burst_boom_b.wav";
        public const string ResCrackleA = "SailwindNewYearFireworks.Assets.Audio.crackle_a.wav";
        public const string ResCrackleB = "SailwindNewYearFireworks.Assets.Audio.crackle_b.wav";

        public static readonly string[] AllEmbeddedAudioResources =
        {
            ResFuseSizzle,
            ResMortarThumpA,
            ResMortarThumpB,
            ResRocketWhistleA,
            ResRocketWhistleB,
            ResBurstBoomA,
            ResBurstBoomB,
            ResCrackleA,
            ResCrackleB,
        };

        private static readonly string[] MortarResources = { ResMortarThumpA, ResMortarThumpB };
        private static readonly string[] WhistleResources = { ResRocketWhistleA, ResRocketWhistleB };
        private static readonly string[] BurstBoomResources = { ResBurstBoomA, ResBurstBoomB };
        private static readonly string[] CrackleResources = { ResCrackleA, ResCrackleB };

        private sealed class TrackedOneShot
        {
            public GameObject Go;
            public AudioSource Source;
            public float ExpireAtUnscaled;
            public bool HighPriority;
            public bool Paused;
        }

        private static readonly FieldInfo FootstepsAudioField =
            typeof(FootstepsAudio).GetField("audio", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly List<TrackedOneShot> ActiveOneShots = new List<TrackedOneShot>();

        private static bool _built;
        private static FireworkAudioMode _audioMode = FireworkAudioMode.RealHybrid;
        private static AudioClip _fuseLoopClip;
        private static AudioClip[] _mortarThumpClips;
        private static AudioClip[] _whistleClips;
        private static AudioClip[] _burstBoomClips;
        private static AudioClip[] _crackleClips;
        private static AnimationCurve _customRolloffCurve;

        private static AudioMixerGroup _cachedMixerGroup;
        private static float _mixerProbeRetryAt;

        public static FireworkAudioMode AudioMode => _audioMode;

        public static AudioClip FuseSizzleLoopClip
        {
            get
            {
                EnsureBuilt();
                return _fuseLoopClip;
            }
        }

        public static AudioClip MortarThumpClip => GetMortarThumpClip(0u);
        public static AudioClip RocketWhistleClip => GetRocketWhistleClip(0u);
        public static AudioClip BurstBoomClip => GetBurstBoomClip(0u);
        public static AudioClip CrackleClip => GetCrackleClip(0u);

        public static AudioClip GetMortarThumpClip(uint seed)
        {
            EnsureBuilt();
            return PickClip(_mortarThumpClips, seed, 0u);
        }

        public static AudioClip GetRocketWhistleClip(uint seed)
        {
            EnsureBuilt();
            return PickClip(_whistleClips, seed, 1u);
        }

        public static AudioClip GetBurstBoomClip(uint seed)
        {
            EnsureBuilt();
            return PickClip(_burstBoomClips, seed, 2u);
        }

        public static AudioClip GetCrackleClip(uint seed)
        {
            EnsureBuilt();
            return PickClip(_crackleClips, seed, 3u);
        }

        /// <summary>
        /// Deterministic hybrid variation picker. Consecutive rocket UIDs alternate between
        /// A and B variants across every stage, while higher UID bits vary A/B stage pairings.
        /// </summary>
        public static int PickVariantIndex(uint seed, uint stageOffset, int count)
        {
            if (count <= 1)
                return 0;
            uint mixed = (seed ^ (seed >> 3) ^ (seed >> 7)) + stageOffset;
            return (int)(mixed % (uint)count);
        }

        public static void SetAudioMode(FireworkAudioMode mode, ManualLogSource logger = null)
        {
            if (_audioMode == mode && _built)
                return;

            _audioMode = mode;
            Dispose();
            EnsureBuilt(logger);
        }

        public static void EnsureBuilt(ManualLogSource logger = null)
        {
            if (_built &&
                _fuseLoopClip != null &&
                HasAnyClip(_mortarThumpClips) &&
                HasAnyClip(_whistleClips) &&
                HasAnyClip(_burstBoomClips) &&
                HasAnyClip(_crackleClips))
            {
                return;
            }

            try
            {
                bool useReal = _audioMode == FireworkAudioMode.RealHybrid;

                if (_fuseLoopClip == null)
                {
                    _fuseLoopClip = useReal
                        ? (TryLoadEmbeddedClip(ResFuseSizzle, "NewYearFuseSizzleReal", logger) ?? BuildFuseSizzleLoopClip())
                        : BuildFuseSizzleLoopClip();
                }

                if (!HasAnyClip(_mortarThumpClips))
                {
                    _mortarThumpClips = useReal
                        ? LoadEmbeddedVariantArray(MortarResources, "NewYearMortarThumpReal", BuildMortarThumpClip, logger)
                        : new[] { BuildMortarThumpClip() };
                }

                if (!HasAnyClip(_whistleClips))
                {
                    _whistleClips = useReal
                        ? LoadEmbeddedVariantArray(WhistleResources, "NewYearRocketWhistleReal", BuildRocketWhistleClip, logger)
                        : new[] { BuildRocketWhistleClip() };
                }

                if (!HasAnyClip(_burstBoomClips))
                {
                    _burstBoomClips = useReal
                        ? LoadEmbeddedVariantArray(BurstBoomResources, "NewYearBurstBoomReal", BuildBurstBoomClip, logger)
                        : new[] { BuildBurstBoomClip() };
                }

                if (!HasAnyClip(_crackleClips))
                {
                    _crackleClips = useReal
                        ? LoadEmbeddedVariantArray(CrackleResources, "NewYearCrackleReal", BuildCrackleClip, logger)
                        : new[] { BuildCrackleClip() };
                }

                _built = _fuseLoopClip != null &&
                         HasAnyClip(_mortarThumpClips) &&
                         HasAnyClip(_whistleClips) &&
                         HasAnyClip(_burstBoomClips) &&
                         HasAnyClip(_crackleClips);

                if (_built && logger != null)
                {
                    logger.LogInfo("[NewYearFireworks] Audio ready (mode=" + _audioMode +
                        ", mortar=" + ClipCount(_mortarThumpClips) +
                        ", whistle=" + ClipCount(_whistleClips) +
                        ", boom=" + ClipCount(_burstBoomClips) +
                        ", crackle=" + ClipCount(_crackleClips) + ")");
                }
            }
            catch (Exception ex)
            {
                Dispose();
                if (logger != null)
                    logger.LogWarning("[NewYearFireworks] Failed to build firework audio clips: " + ex.Message);
            }
        }

        public static float ComputeAcousticDelay(Vector3 worldPos, bool enabled, CoopModBridge coop = null)
        {
            if (!enabled)
                return 0f;

            Camera cam = FireworkCoords.ResolveActiveCamera(coop);
            if (cam == null)
                return 0f;

            float dist = Vector3.Distance(cam.transform.position, worldPos);
            return Mathf.Clamp(dist / SpeedOfSoundMetersPerSec, 0f, MaxAcousticDelaySeconds);
        }

        public static void Configure3DAudioSource(AudioSource src, float minDistance, float maxDistance)
        {
            if (src == null) return;

            EnsureRolloffCurve();
            src.spatialBlend = 1f;
            src.rolloffMode = AudioRolloffMode.Custom;
            src.minDistance = Mathf.Max(1f, minDistance);
            src.maxDistance = Mathf.Max(src.minDistance + 1f, maxDistance);
            src.SetCustomCurve(AudioSourceCurveType.CustomRolloff, _customRolloffCurve);
            src.dopplerLevel = 0f;

            AudioMixerGroup mixer = ResolveWorldSfxMixerGroup();
            if (mixer != null)
                src.outputAudioMixerGroup = mixer;
        }

        public static void PlayOneShot3D(
            AudioClip clip,
            Vector3 worldPos,
            float volume,
            float minDistance,
            float maxDistance,
            float pitch = 1.0f,
            float delaySeconds = 0f,
            CoopModBridge coop = null,
            bool highPriority = true)
        {
            if (clip == null || volume <= 0.001f || Time.timeScale <= 0.0001f)
                return;

            Camera cam = FireworkCoords.ResolveActiveCamera(coop);
            float clampedMax = Mathf.Max(Mathf.Max(1f, minDistance) + 1f, maxDistance);
            if (cam != null && (cam.transform.position - worldPos).sqrMagnitude > clampedMax * clampedMax)
                return;

            float nowUnscaled = Time.unscaledTime;
            PruneExpiredOneShots(nowUnscaled);

            if (ActiveOneShots.Count >= MaxConcurrentOneShots)
            {
                if (!highPriority)
                    return;

                int evictIdx = -1;
                for (int i = 0; i < ActiveOneShots.Count; i++)
                {
                    if (!ActiveOneShots[i].HighPriority)
                    {
                        evictIdx = i;
                        break;
                    }
                }
                if (evictIdx < 0) evictIdx = 0;

                TrackedOneShot victim = ActiveOneShots[evictIdx];
                ActiveOneShots.RemoveAt(evictIdx);
                DestroyTrackedOneShot(victim);
            }

            var go = new GameObject("NewYearFirework_OneShotAudio");
            if (Refs.shiftingWorld != null)
                go.transform.SetParent(Refs.shiftingWorld, false);
            go.transform.position = worldPos;

            float clampedPitch = Mathf.Clamp(pitch, 0.70f, 1.40f);
            float clampedDelay = Mathf.Max(0f, delaySeconds);

            AudioSource src = go.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = false;
            src.clip = clip;
            src.pitch = clampedPitch;
            Configure3DAudioSource(src, minDistance, clampedMax);
            src.volume = Mathf.Clamp01(volume);

            if (clampedDelay > 0.005f)
                src.PlayDelayed(clampedDelay);
            else
                src.Play();

            ActiveOneShots.Add(new TrackedOneShot
            {
                Go = go,
                Source = src,
                ExpireAtUnscaled = nowUnscaled + clampedDelay + (clip.length / clampedPitch) + 0.35f,
                HighPriority = highPriority,
                Paused = false,
            });
        }

        public static void Tick(float nowUnscaled, bool paused)
        {
            for (int i = ActiveOneShots.Count - 1; i >= 0; i--)
            {
                TrackedOneShot item = ActiveOneShots[i];
                if (item.Go == null || item.Source == null || nowUnscaled >= item.ExpireAtUnscaled)
                {
                    ActiveOneShots.RemoveAt(i);
                    DestroyTrackedOneShot(item);
                    continue;
                }

                if (paused && !item.Paused)
                {
                    if (item.Source.isPlaying)
                        item.Source.Pause();
                    item.Paused = true;
                }
                else if (!paused && item.Paused)
                {
                    item.Source.UnPause();
                    item.Paused = false;
                }
            }
        }

        public static void StopAndClearAllOneShots()
        {
            for (int i = ActiveOneShots.Count - 1; i >= 0; i--)
            {
                TrackedOneShot item = ActiveOneShots[i];
                DestroyTrackedOneShot(item);
            }
            ActiveOneShots.Clear();
        }

        private static void PruneExpiredOneShots(float nowUnscaled)
        {
            for (int i = ActiveOneShots.Count - 1; i >= 0; i--)
            {
                TrackedOneShot item = ActiveOneShots[i];
                if (item.Go == null || item.Source == null || nowUnscaled >= item.ExpireAtUnscaled)
                {
                    ActiveOneShots.RemoveAt(i);
                    DestroyTrackedOneShot(item);
                }
            }
        }

        private static void DestroyTrackedOneShot(TrackedOneShot item)
        {
            if (item == null) return;
            if (item.Source != null && item.Source.isPlaying)
                item.Source.Stop();
            if (item.Go != null)
                UnityEngine.Object.Destroy(item.Go);
        }

        public static AudioMixerGroup ResolveWorldSfxMixerGroup()
        {
            if (_cachedMixerGroup != null)
                return _cachedMixerGroup;

            float now = Time.unscaledTime;
            if (now < _mixerProbeRetryAt)
                return null;
            _mixerProbeRetryAt = now + 2.0f;

            try
            {
                FootstepsAudio footsteps = UnityEngine.Object.FindObjectOfType<FootstepsAudio>();
                if (footsteps != null && FootstepsAudioField != null)
                {
                    AudioSource template = FootstepsAudioField.GetValue(footsteps) as AudioSource;
                    if (template != null && template.outputAudioMixerGroup != null)
                        _cachedMixerGroup = template.outputAudioMixerGroup;
                }
            }
            catch
            {
            }
            return _cachedMixerGroup;
        }

        public static void Dispose()
        {
            StopAndClearAllOneShots();
            DestroyClip(ref _fuseLoopClip);
            DestroyClipArray(ref _mortarThumpClips);
            DestroyClipArray(ref _whistleClips);
            DestroyClipArray(ref _burstBoomClips);
            DestroyClipArray(ref _crackleClips);
            _built = false;
        }

        private static bool HasAnyClip(AudioClip[] clips)
        {
            if (clips == null || clips.Length == 0)
                return false;
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i] != null)
                    return true;
            }
            return false;
        }

        private static int ClipCount(AudioClip[] clips)
        {
            if (clips == null) return 0;
            int n = 0;
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i] != null) n++;
            }
            return n;
        }

        private static AudioClip PickClip(AudioClip[] clips, uint seed, uint stageOffset)
        {
            if (clips == null || clips.Length == 0)
                return null;
            int idx = PickVariantIndex(seed, stageOffset, clips.Length);
            if (clips[idx] != null)
                return clips[idx];
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i] != null)
                    return clips[i];
            }
            return null;
        }

        private static AudioClip[] LoadEmbeddedVariantArray(
            string[] resourceNames,
            string clipNamePrefix,
            Func<AudioClip> fallbackBuilder,
            ManualLogSource logger)
        {
            var loaded = new List<AudioClip>(resourceNames.Length);
            for (int i = 0; i < resourceNames.Length; i++)
            {
                AudioClip clip = TryLoadEmbeddedClip(resourceNames[i], clipNamePrefix + "_" + i, logger);
                if (clip != null)
                    loaded.Add(clip);
            }

            if (loaded.Count > 0)
                return loaded.ToArray();

            AudioClip fallback = fallbackBuilder();
            return fallback != null ? new[] { fallback } : new AudioClip[0];
        }

        private static AudioClip TryLoadEmbeddedClip(string resourceName, string clipName, ManualLogSource logger)
        {
            try
            {
                Assembly asm = typeof(FireworkAudio).Assembly;
                using (Stream stream = asm.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                    {
                        if (logger != null)
                            logger.LogWarning("[NewYearFireworks] Missing embedded audio resource: " + resourceName);
                        return null;
                    }

                    if (!WavDecoder.TryDecode(stream, out float[] samples, out int channels, out int sampleRate, out string err))
                    {
                        if (logger != null)
                            logger.LogWarning("[NewYearFireworks] Failed to decode " + resourceName + ": " + err);
                        return null;
                    }

                    int lengthSamples = samples.Length / channels;
                    AudioClip clip = AudioClip.Create(clipName, lengthSamples, channels, sampleRate, false);
                    clip.hideFlags = HideFlags.HideAndDontSave;
                    if (!clip.SetData(samples, 0))
                    {
                        UnityEngine.Object.Destroy(clip);
                        if (logger != null)
                            logger.LogWarning("[NewYearFireworks] AudioClip.SetData failed for " + resourceName);
                        return null;
                    }
                    return clip;
                }
            }
            catch (Exception ex)
            {
                if (logger != null)
                    logger.LogWarning("[NewYearFireworks] Exception loading " + resourceName + ": " + ex.Message);
                return null;
            }
        }

        private static void EnsureRolloffCurve()
        {
            if (_customRolloffCurve != null)
                return;

            _customRolloffCurve = new AnimationCurve(
                new Keyframe(0.00f, 1.00f),
                new Keyframe(0.06f, 0.58f),
                new Keyframe(0.18f, 0.28f),
                new Keyframe(0.40f, 0.12f),
                new Keyframe(0.70f, 0.04f),
                new Keyframe(1.00f, 0.00f));
        }

        private static void DestroyClip(ref AudioClip clip)
        {
            if (clip != null)
            {
                UnityEngine.Object.Destroy(clip);
                clip = null;
            }
        }

        private static void DestroyClipArray(ref AudioClip[] clips)
        {
            if (clips == null)
                return;
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i] != null)
                    UnityEngine.Object.Destroy(clips[i]);
            }
            clips = null;
        }

        private static AudioClip BuildFuseSizzleLoopClip()
        {
            const float duration = 1.60f;
            int count = Mathf.RoundToInt(duration * SampleRate);
            float[] raw = new float[count + 512];
            var rng = new System.Random(5101);
            float lp1 = 0f;
            float lp2 = 0f;

            for (int i = 0; i < raw.Length; i++)
            {
                float n = (float)(rng.NextDouble() * 2.0 - 1.0);
                lp1 += 0.42f * (n - lp1);
                lp2 += 0.10f * (n - lp2);
                float hiss = (lp1 - lp2 * 0.65f) * 0.44f;
                float spark = rng.NextDouble() < 0.018 ? (float)(rng.NextDouble() * 2.0 - 1.0) * 0.62f : 0f;
                raw[i] = hiss + spark;
            }

            const int fadeLen = 256;
            float[] samples = new float[count];
            for (int i = 0; i < count; i++)
                samples[i] = Mathf.Clamp(raw[i], -0.85f, 0.85f);

            for (int i = 0; i < fadeLen; i++)
            {
                float blend = 0.5f - 0.5f * Mathf.Cos((i / (float)fadeLen) * Mathf.PI);
                samples[i] = Mathf.Clamp(Mathf.Lerp(raw[count + i], samples[i], blend), -0.85f, 0.85f);
            }

            AudioClip clip = AudioClip.Create("NewYearFuseSizzle", count, 1, SampleRate, false);
            clip.hideFlags = HideFlags.HideAndDontSave;
            clip.SetData(samples, 0);
            return clip;
        }

        private static AudioClip BuildMortarThumpClip()
        {
            const float duration = 0.48f;
            int count = Mathf.RoundToInt(duration * SampleRate);
            float[] samples = new float[count];
            var rng = new System.Random(6203);
            double phase = 0.0;
            float lp = 0f;
            float bp = 0f;

            for (int i = 0; i < count; i++)
            {
                float t = i / (float)SampleRate;
                float freq = Mathf.Lerp(155f, 44f, Mathf.Clamp01(t / 0.14f));
                phase += (freq * Math.PI * 2.0) / SampleRate;

                float thump = Mathf.Sin((float)phase) * Mathf.Exp(-t / 0.075f) * 0.82f;
                float n = (float)(rng.NextDouble() * 2.0 - 1.0);
                lp += 0.22f * (n - lp);
                bp += 0.06f * (lp - bp);
                float blast = (lp - bp * 0.4f) * Mathf.Exp(-t / 0.11f) * 0.78f;

                float atk = Mathf.Min(1f, t / 0.003f);
                float tail = Mathf.Min(1f, (duration - t) / 0.05f);
                samples[i] = Mathf.Clamp((thump + blast) * atk * tail, -0.95f, 0.95f);
            }

            AudioClip clip = AudioClip.Create("NewYearMortarThump", count, 1, SampleRate, false);
            clip.hideFlags = HideFlags.HideAndDontSave;
            clip.SetData(samples, 0);
            return clip;
        }

        private static AudioClip BuildRocketWhistleClip()
        {
            const float duration = 1.35f;
            int count = Mathf.RoundToInt(duration * SampleRate);
            float[] samples = new float[count];
            var rng = new System.Random(7307);
            double phase = 0.0;
            float lp = 0f;
            float lp2 = 0f;

            for (int i = 0; i < count; i++)
            {
                float t = i / (float)SampleRate;
                float u = Mathf.Clamp01(t / duration);
                float baseFreq = Mathf.Lerp(1450f, 2280f, Mathf.Sin(u * Mathf.PI * 0.78f));
                float vibrato = Mathf.Sin(t * 28f) * 42f;
                phase += ((baseFreq + vibrato) * Math.PI * 2.0) / SampleRate;

                float whistleEnv = Mathf.Sin(u * Mathf.PI) * Mathf.Lerp(1.0f, 0.45f, u);
                float whistle = (Mathf.Sin((float)phase) + 0.18f * Mathf.Sin((float)(phase * 2.0))) * whistleEnv * 0.30f;

                float n = (float)(rng.NextDouble() * 2.0 - 1.0);
                lp += 0.30f * (n - lp);
                lp2 += 0.08f * (lp - lp2);
                float air = (lp - lp2) * Mathf.Exp(-t * 1.15f) * 0.46f;

                float atk = Mathf.Min(1f, t / 0.03f);
                float tail = Mathf.Min(1f, (duration - t) / 0.14f);
                samples[i] = Mathf.Clamp((whistle + air) * atk * tail, -0.90f, 0.90f);
            }

            AudioClip clip = AudioClip.Create("NewYearRocketWhistle", count, 1, SampleRate, false);
            clip.hideFlags = HideFlags.HideAndDontSave;
            clip.SetData(samples, 0);
            return clip;
        }

        private static AudioClip BuildBurstBoomClip()
        {
            const float duration = 1.90f;
            int count = Mathf.RoundToInt(duration * SampleRate);
            float[] samples = new float[count];
            var rng = new System.Random(8411);
            double phase = 0.0;
            float lpFast = 0f;
            float lpDeep = 0f;
            float echoBuf = 0f;

            for (int i = 0; i < count; i++)
            {
                float t = i / (float)SampleRate;
                float subFreq = Mathf.Lerp(125f, 30f, Mathf.Clamp01(t / 0.22f));
                phase += (subFreq * Math.PI * 2.0) / SampleRate;
                float subPunch = Mathf.Sin((float)phase) * Mathf.Exp(-t / 0.11f) * 0.90f;

                float n = (float)(rng.NextDouble() * 2.0 - 1.0);
                lpFast += 0.36f * (n - lpFast);
                lpDeep += 0.032f * (n - lpDeep);

                float crack = lpFast * Mathf.Exp(-t / 0.045f) * 0.95f;
                float rumble = lpDeep * (0.65f * Mathf.Exp(-t / 0.48f) + 0.35f * Mathf.Exp(-t / 1.10f)) * 1.65f;

                // Subtle rolling echo reflection over open water
                float echoMod = 0.5f + 0.5f * Mathf.Sin(t * 9.5f);
                echoBuf = Mathf.Lerp(echoBuf, lpDeep * echoMod, 0.08f);
                float horizonRoll = t > 0.18f ? echoBuf * Mathf.Exp(-(t - 0.18f) / 0.65f) * 0.95f : 0f;

                float atk = Mathf.Min(1f, t / 0.002f);
                float tail = Mathf.Min(1f, (duration - t) / 0.18f);
                float raw = (subPunch + crack + rumble + horizonRoll) * atk * tail;
                samples[i] = (float)Math.Tanh(raw * 1.15f) * 0.92f;
            }

            AudioClip clip = AudioClip.Create("NewYearBurstBoom", count, 1, SampleRate, false);
            clip.hideFlags = HideFlags.HideAndDontSave;
            clip.SetData(samples, 0);
            return clip;
        }

        private static AudioClip BuildCrackleClip()
        {
            const float duration = 1.25f;
            int count = Mathf.RoundToInt(duration * SampleRate);
            float[] samples = new float[count];
            var rng = new System.Random(9523);

            // Place 28 crisp micro-pops distributed over 0..0.95s
            int[] popStarts = new int[28];
            float[] popAmps = new float[28];
            float[] popPitch = new float[28];
            for (int p = 0; p < popStarts.Length; p++)
            {
                double u = rng.NextDouble();
                float startSec = (float)(u * 0.88);
                popStarts[p] = Mathf.RoundToInt(startSec * SampleRate);
                popAmps[p] = Mathf.Lerp(0.45f, 0.95f, (float)rng.NextDouble()) * (1.0f - startSec * 0.45f);
                popPitch[p] = Mathf.Lerp(420f, 1180f, (float)rng.NextDouble());
            }

            float lp = 0f;
            for (int i = 0; i < count; i++)
            {
                float t = i / (float)SampleRate;
                float n = (float)(rng.NextDouble() * 2.0 - 1.0);
                lp += 0.45f * (n - lp);

                float sum = 0f;
                for (int p = 0; p < popStarts.Length; p++)
                {
                    int delta = i - popStarts[p];
                    if (delta >= 0 && delta < 1100)
                    {
                        float dt = delta / (float)SampleRate;
                        float env = Mathf.Exp(-dt / 0.011f);
                        float snap = Mathf.Sin(dt * popPitch[p] * Mathf.PI * 2f) * 0.55f + lp * 0.85f;
                        sum += snap * env * popAmps[p];
                    }
                }

                float tail = Mathf.Min(1f, (duration - t) / 0.12f);
                samples[i] = Mathf.Clamp(sum * tail * 0.85f, -0.94f, 0.94f);
            }

            AudioClip clip = AudioClip.Create("NewYearCrackle", count, 1, SampleRate, false);
            clip.hideFlags = HideFlags.HideAndDontSave;
            clip.SetData(samples, 0);
            return clip;
        }
    }
}
