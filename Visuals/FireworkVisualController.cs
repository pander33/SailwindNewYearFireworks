using System;
using System.Collections.Generic;
using BepInEx.Logging;
using SailwindCoop.ModBridge;
using SailwindNewYearFireworks.Core;
using UnityEngine;

namespace SailwindNewYearFireworks.Visuals
{
    /// <summary>
    /// Owns all procedural New Year firework visuals: additive ribbon-trail ParticleSystems with
    /// aerodynamic drag, 6 pyrotechnic shell geometries, delayed crackle/crossette stages,
    /// dynamic sail/wave lighting, horizon glare billboards, and the 3D Mortar Battery crate.
    /// Safe against Sailwind's Floating Origin (particle roots stay stationary in Refs.shiftingWorld
    /// with Local simulation space and worldSpace = false trails).
    /// </summary>
    public sealed class FireworkVisualController : IDisposable
    {
        public const int MaxConcurrentRockets = 32;
        public const int MaxConcurrentShows = 6;
        public const float ObserverHorizonCullMeters = 8000f;
        private const float PointLightMaxRangeMeters = 750f;
        private const float PointLightBaseRangeMeters = 220f;
        private const float ParticleDrainSeconds = 3.2f;

        private static readonly int ColorPropId = Shader.PropertyToID("_Color");
        private static readonly int TintColorPropId = Shader.PropertyToID("_TintColor");

        private sealed class ActiveRocket
        {
            public FireworkLaunchData Launch;
            public float AgeSeconds;
            public float AscentDuration;
            public float BurstDuration;
            public bool Detonated;
            public bool SecondaryStageTriggered;
            public bool Extinguished;
            public float ExtinguishedElapsed;
            public Vector3 ApexOffset;
            public float CurrentGlowLuminosity;
            public float CurrentLightIntensity;
            public int PatternSeed;
            public uint TrailRngState;
            public Vector3 PrevRelPos;
            public float LastTrailSparkCarry;

            public GameObject Root;
            public Transform HeadPivot;
            public Transform CometStarPivot;
            public MeshRenderer CometCoreRenderer;
            public MeshRenderer CometHaloRenderer;
            public ParticleSystem AscentParticles;
            public Light RocketLight;

            public Transform BurstAnchor;
            public Transform CoronaPivot;
            public Transform CoronaCoreQuad;
            public Transform CoronaHaloQuad;
            public MeshRenderer CoronaCoreRenderer;
            public MeshRenderer CoronaHaloRenderer;
            public ParticleSystem MainBurstPs;
            public ParticleSystem SecondaryBurstPs;
            public ParticleSystem SmokePs;
        }

        private sealed class ActiveShow
        {
            public FireworkShowData Show;
            public float AgeSeconds;
            public int NextRocketIndex;
            public float TotalDuration;
            public bool FinishedSpawning;

            public GameObject CrateRoot;
            public MeshRenderer CrateRenderer;
            public ParticleSystem FuseSparks;
            public AudioSource FuseAudio;
            public Light FuseLight;
        }

        private readonly CoopModBridge _coop;
        private readonly ManualLogSource _logger;
        private readonly List<ActiveRocket> _rockets = new List<ActiveRocket>();
        private readonly List<ActiveShow> _shows = new List<ActiveShow>();

        private Mesh _quadMesh;
        private Mesh _crateMesh;
        private Texture2D _starCoreTex;
        private Texture2D _haloTex;
        private Texture2D _trailRibbonTex;
        private Texture2D _smokeTex;
        private Texture2D _crateTex;

        private Shader _additiveShader;
        private Shader _alphaShader;
        private Shader _crateShader;

        private Material _quadCoreMaterial;
        private Material _quadHaloMaterial;
        private bool _quadCoreUsesTint;
        private bool _quadHaloUsesTint;

        private Material _starParticleMaterial;
        private Material _trailRibbonMaterial;
        private Material _ascentParticleMaterial;
        private Material _smokeMaterial;
        private Material _crateMaterial;

        private MaterialPropertyBlock _propBlock;
        private AnimationCurve _trailWidthCurve;
        private Gradient _trailColorGradient;
        private Gradient _starAlphaGradient;
        private AnimationCurve _starSizeCurve;
        private AnimationCurve _smokeSizeCurve;
        private Gradient _smokeColorGradient;
        private bool _assetsInitialized;
        private bool _disposed;

        public FireworkVisualController(CoopModBridge coop, ManualLogSource logger)
        {
            _coop = coop;
            _logger = logger;
        }

        public int ActiveRocketCount => _rockets.Count;
        public int ActiveShowCount => _shows.Count;

        public bool SpawnRocket(
            in FireworkLaunchData launch,
            float initialAgeSeconds,
            bool playSounds,
            float audioVolume,
            float lightIntensityMultiplier,
            bool speedOfSoundDelay,
            float particleScale)
        {
            if (_disposed) return false;

            float totalDur = FireworkPalette.TotalDurationSeconds(launch.Style);
            if (initialAgeSeconds >= totalDur)
                return true;

            EnsureSharedAssets();
            if (_quadMesh == null || _starParticleMaterial == null)
                return false;

            float clampedAge = Mathf.Max(0f, initialAgeSeconds);
            float ascentDur = FireworkPalette.AscentDurationSeconds(launch.Style);

            FireworkVec3 checkRealPos = clampedAge < ascentDur
                ? FireworkBallistics.EvaluateAscent(launch, clampedAge).RealPosition
                : FireworkBallistics.EvaluateApex(launch);

            Vector3 checkLocalPos = FireworkCoords.ToLocal(FireworkCoords.ToUnity(checkRealPos));
            Camera cam = FireworkCoords.ResolveActiveCamera(_coop);
            if (cam != null && (cam.transform.position - checkLocalPos).sqrMagnitude > ObserverHorizonCullMeters * ObserverHorizonCullMeters)
                return false;

            EnsureRocketCapacity();

            ActiveRocket rocket = BuildRocketObject(launch, clampedAge, playSounds, audioVolume, lightIntensityMultiplier, speedOfSoundDelay, particleScale);
            if (rocket == null)
                return false;

            _rockets.Add(rocket);
            return true;
        }

        public bool SpawnShow(
            in FireworkShowData show,
            float initialAgeSeconds,
            bool playAudio,
            float audioVolume,
            float lightIntensityMultiplier,
            bool speedOfSoundDelay,
            float particleScale)
        {
            if (_disposed) return false;

            float totalDur = FireworkShowChoreographer.ComputeTotalShowDuration(show);
            if (initialAgeSeconds >= totalDur)
                return true;

            EnsureSharedAssets();
            if (_crateMesh == null)
                return false;

            ResolveShowWorldPose(show, out Vector3 initialWorldPos, out Quaternion initialWorldRot, out bool boatPoseResolved);
            bool crateVisible = !show.FromBoat || boatPoseResolved;

            Camera cam = FireworkCoords.ResolveActiveCamera(_coop);
            if (cam != null && (cam.transform.position - initialWorldPos).sqrMagnitude > ObserverHorizonCullMeters * ObserverHorizonCullMeters)
                return false;

            EnsureShowCapacity();

            float clampedAge = Mathf.Max(0f, initialAgeSeconds);
            var crateRoot = new GameObject("NewYearMortarBattery_" + show.ShowUid);
            Transform simSpace = Refs.shiftingWorld;
            if (simSpace != null)
                crateRoot.transform.SetParent(simSpace, false);
            crateRoot.transform.position = initialWorldPos;
            crateRoot.transform.rotation = initialWorldRot;

            var meshGo = new GameObject("CrateMesh");
            meshGo.transform.SetParent(crateRoot.transform, false);
            meshGo.AddComponent<MeshFilter>().sharedMesh = _crateMesh;
            MeshRenderer crateRenderer = meshGo.AddComponent<MeshRenderer>();
            if (_crateMaterial != null)
                crateRenderer.sharedMaterial = _crateMaterial;
            crateRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            crateRenderer.receiveShadows = true;
            crateRenderer.enabled = crateVisible;

            ParticleSystem fuseSparks = CreateFuseSparkSystem(crateRoot.transform);
            if (fuseSparks != null && crateVisible && clampedAge < FireworkShowChoreographer.FuseDurationSeconds + 0.15f)
                fuseSparks.Play();

            Light fuseLight = new GameObject("FuseLight").AddComponent<Light>();
            fuseLight.transform.SetParent(crateRoot.transform, false);
            fuseLight.transform.localPosition = new Vector3(0f, 0.42f, 0f);
            fuseLight.type = LightType.Point;
            fuseLight.shadows = LightShadows.None;
            fuseLight.color = new Color(1.0f, 0.72f, 0.30f, 1f);
            fuseLight.range = 8.5f;
            fuseLight.intensity = 1.4f;
            fuseLight.enabled = crateVisible && clampedAge < FireworkShowChoreographer.FuseDurationSeconds;

            AudioSource fuseAudio = crateRoot.AddComponent<AudioSource>();
            fuseAudio.loop = true;
            fuseAudio.playOnAwake = false;
            FireworkAudio.Configure3DAudioSource(fuseAudio, minDistance: 3f, maxDistance: 65f);
            fuseAudio.clip = FireworkAudio.FuseSizzleLoopClip;
            fuseAudio.volume = 0f;

            var activeShow = new ActiveShow
            {
                Show = show,
                AgeSeconds = clampedAge,
                NextRocketIndex = 0,
                TotalDuration = totalDur,
                FinishedSpawning = false,
                CrateRoot = crateRoot,
                CrateRenderer = crateRenderer,
                FuseSparks = fuseSparks,
                FuseAudio = fuseAudio,
                FuseLight = fuseLight,
            };

            // Catch up late-joiners by spawning any in-flight rockets from this mortar show (silent catch-up)
            while (activeShow.NextRocketIndex < show.RocketCount)
            {
                FireworkShowChoreographer.GetRocketSpec(
                    show,
                    activeShow.NextRocketIndex,
                    out uint childUid,
                    out FireworkStyle childStyle,
                    out float fireAtSec,
                    out float yawOffsetDeg,
                    out float pitchDeg,
                    out FireworkVec3 localMuzzle);

                if (fireAtSec > clampedAge)
                    break;

                float childAge = clampedAge - fireAtSec;
                float childTotalDur = FireworkPalette.TotalDurationSeconds(childStyle);
                if (childAge < childTotalDur - 0.15f)
                {
                    FireworkLaunchData childLaunch = BuildShowChildLaunch(
                        show, childUid, childStyle, fireAtSec, yawOffsetDeg, pitchDeg, localMuzzle,
                        initialWorldPos, initialWorldRot);
                    SpawnRocket(
                        childLaunch,
                        childAge,
                        playSounds: false,
                        audioVolume: audioVolume,
                        lightIntensityMultiplier: lightIntensityMultiplier,
                        speedOfSoundDelay: speedOfSoundDelay,
                        particleScale: particleScale);
                }
                activeShow.NextRocketIndex++;
            }

            if (activeShow.NextRocketIndex >= show.RocketCount)
                activeShow.FinishedSpawning = true;

            _shows.Add(activeShow);
            return true;
        }

        public void Tick(
            float dt,
            float audioVolume,
            float lightIntensityMultiplier,
            bool speedOfSoundDelay,
            float particleScale)
        {
            if (_disposed)
                return;

            Camera cam = FireworkCoords.ResolveActiveCamera(_coop);
            Transform simSpace = Refs.shiftingWorld;
            bool worldPaused = Time.timeScale <= 0.0001f;

            FireworkAudio.Tick(Time.unscaledTime, worldPaused);
            TickShows(dt, simSpace, audioVolume, lightIntensityMultiplier, speedOfSoundDelay, particleScale, worldPaused);
            TickRockets(dt, cam, simSpace, audioVolume, lightIntensityMultiplier, speedOfSoundDelay, particleScale);
        }

        public void LateTick()
        {
            if (_disposed || _rockets.Count == 0)
                return;

            Camera cam = FireworkCoords.ResolveActiveCamera(_coop);
            if (cam == null) return;

            Quaternion camRot = cam.transform.rotation;
            Vector3 camPos = cam.transform.position;

            for (int i = 0; i < _rockets.Count; i++)
            {
                ActiveRocket r = _rockets[i];
                if (r.Extinguished || r.Root == null)
                    continue;

                if (!r.Detonated && r.CometStarPivot != null)
                {
                    r.CometStarPivot.rotation = camRot;
                    float cometDist = Vector3.Distance(camPos, r.CometStarPivot.position);
                    float cometScale = Mathf.Clamp(0.85f + cometDist * 0.0055f, 0.85f, 14f);
                    r.CometStarPivot.localScale = new Vector3(cometScale, cometScale, 1f);
                }

                if (r.Detonated && r.CoronaPivot != null)
                {
                    r.CoronaPivot.rotation = camRot;
                    float dist = Vector3.Distance(camPos, r.CoronaPivot.position);
                    float lum = r.CurrentGlowLuminosity;

                    if (r.CoronaCoreQuad != null && r.CoronaHaloQuad != null)
                    {
                        // Adaptive billboard size so fireworks remain dazzling on the horizon 2-8 km away
                        float scale = Mathf.Clamp(1.0f + dist * 0.011f, 1.0f, 38f);
                        float coreSize = scale * (0.95f + 1.15f * lum);
                        float haloSize = scale * (3.20f + 3.40f * lum);
                        r.CoronaCoreQuad.localScale = new Vector3(coreSize, coreSize, 1f);
                        r.CoronaHaloQuad.localScale = new Vector3(haloSize, haloSize, 1f);
                    }
                }

                if (r.RocketLight != null)
                {
                    float lightDist = Vector3.Distance(camPos, r.RocketLight.transform.position);
                    r.RocketLight.enabled = lightDist <= PointLightMaxRangeMeters && r.CurrentLightIntensity > 0.01f;
                }
            }
        }

        public void ClearAll()
        {
            FireworkAudio.StopAndClearAllOneShots();

            for (int i = _rockets.Count - 1; i >= 0; i--)
                DestroyRocketObject(_rockets[i]);
            _rockets.Clear();

            for (int i = _shows.Count - 1; i >= 0; i--)
                DestroyShowObject(_shows[i]);
            _shows.Clear();
        }

        public void PauseActiveAudio()
        {
            if (_disposed) return;

            FireworkAudio.Tick(Time.unscaledTime, paused: true);

            for (int i = 0; i < _shows.Count; i++)
            {
                ActiveShow s = _shows[i];
                if (s.FuseAudio != null)
                {
                    if (s.FuseAudio.isPlaying)
                        s.FuseAudio.Pause();
                    s.FuseAudio.volume = 0f;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ClearAll();

            DestroyAsset(ref _quadMesh);
            DestroyAsset(ref _crateMesh);
            DestroyAsset(ref _starCoreTex);
            DestroyAsset(ref _haloTex);
            DestroyAsset(ref _trailRibbonTex);
            DestroyAsset(ref _smokeTex);
            DestroyAsset(ref _crateTex);

            DestroyAsset(ref _quadCoreMaterial);
            DestroyAsset(ref _quadHaloMaterial);
            DestroyAsset(ref _starParticleMaterial);
            DestroyAsset(ref _trailRibbonMaterial);
            DestroyAsset(ref _ascentParticleMaterial);
            DestroyAsset(ref _smokeMaterial);
            DestroyAsset(ref _crateMaterial);
            _assetsInitialized = false;
        }

        private void TickShows(
            float dt,
            Transform simSpace,
            float audioVolume,
            float lightIntensityMultiplier,
            bool speedOfSoundDelay,
            float particleScale,
            bool worldPaused)
        {
            for (int i = _shows.Count - 1; i >= 0; i--)
            {
                ActiveShow s = _shows[i];
                if (s.CrateRoot == null)
                {
                    _shows.RemoveAt(i);
                    continue;
                }

                if (simSpace != null && s.CrateRoot.transform.parent != simSpace)
                    s.CrateRoot.transform.SetParent(simSpace, worldPositionStays: true);

                ResolveShowWorldPose(s.Show, out Vector3 worldPos, out Quaternion worldRot, out bool boatPoseResolved);
                if (boatPoseResolved || (FireworkCoords.IsOriginReady && !FireworkCoords.IsOriginShifting))
                {
                    s.CrateRoot.transform.position = worldPos;
                    s.CrateRoot.transform.rotation = worldRot;
                }
                else
                {
                    worldPos = s.CrateRoot.transform.position;
                    worldRot = s.CrateRoot.transform.rotation;
                }

                bool crateVisible = !s.Show.FromBoat || boatPoseResolved;
                if (s.CrateRenderer != null)
                    s.CrateRenderer.enabled = crateVisible;

                s.AgeSeconds += dt;

                bool fuseActive = s.AgeSeconds < FireworkShowChoreographer.FuseDurationSeconds;
                if (s.FuseSparks != null)
                {
                    if ((!fuseActive || !crateVisible) && s.FuseSparks.isPlaying)
                        s.FuseSparks.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                    else if (fuseActive && crateVisible && !s.FuseSparks.isPlaying)
                        s.FuseSparks.Play();
                }

                if (s.FuseLight != null)
                {
                    s.FuseLight.enabled = crateVisible && fuseActive;
                    if (s.FuseLight.enabled)
                        s.FuseLight.intensity = 1.2f + 0.6f * Mathf.Sin(s.AgeSeconds * 41f);
                }

                if (s.FuseAudio != null)
                {
                    if (!fuseActive || !crateVisible || worldPaused || audioVolume <= 0.001f)
                    {
                        if (s.FuseAudio.isPlaying)
                            s.FuseAudio.Stop();
                        s.FuseAudio.volume = 0f;
                    }
                    else
                    {
                        if (s.FuseAudio.outputAudioMixerGroup == null)
                        {
                            var mixer = FireworkAudio.ResolveWorldSfxMixerGroup();
                            if (mixer != null)
                                s.FuseAudio.outputAudioMixerGroup = mixer;
                        }
                        AudioClip fuseClip = FireworkAudio.FuseSizzleLoopClip;
                        if (s.FuseAudio.clip != fuseClip)
                            s.FuseAudio.clip = fuseClip;
                        s.FuseAudio.volume = Mathf.Clamp01(audioVolume) * 0.65f;
                        if (!s.FuseAudio.isPlaying && s.FuseAudio.clip != null)
                            s.FuseAudio.Play();
                    }
                }

                if (!FireworkCoords.IsOriginShifting)
                {
                    while (s.NextRocketIndex < s.Show.RocketCount)
                    {
                        FireworkShowChoreographer.GetRocketSpec(
                            s.Show,
                            s.NextRocketIndex,
                            out uint childUid,
                            out FireworkStyle childStyle,
                            out float fireAtSec,
                            out float yawOffsetDeg,
                            out float pitchDeg,
                            out FireworkVec3 localMuzzle);

                        if (s.AgeSeconds < fireAtSec)
                            break;

                        FireworkLaunchData childLaunch = BuildShowChildLaunch(
                            s.Show, childUid, childStyle, fireAtSec, yawOffsetDeg, pitchDeg, localMuzzle,
                            worldPos, worldRot);

                        SpawnRocket(
                            childLaunch,
                            initialAgeSeconds: Mathf.Max(0f, s.AgeSeconds - fireAtSec),
                            playSounds: true,
                            audioVolume: audioVolume,
                            lightIntensityMultiplier: lightIntensityMultiplier,
                            speedOfSoundDelay: speedOfSoundDelay,
                            particleScale: particleScale);

                        if (crateVisible && s.FuseSparks != null)
                        {
                            Vector3 sparkLocalPos = FireworkCoords.ToUnity(localMuzzle) - s.FuseSparks.transform.localPosition;
                            var rng = new System.Random(unchecked((int)(childUid ^ 0x4A91F23u)));
                            for (int k = 0; k < 8; k++)
                            {
                                Vector3 spread = new Vector3(
                                    (float)(rng.NextDouble() * 2.0 - 1.0) * 1.4f,
                                    2.8f + (float)rng.NextDouble() * 3.8f,
                                    (float)(rng.NextDouble() * 2.0 - 1.0) * 1.4f);
                                var burstEmit = new ParticleSystem.EmitParams
                                {
                                    position = sparkLocalPos,
                                    velocity = spread,
                                    startSize = 0.18f + (float)rng.NextDouble() * 0.14f,
                                    startLifetime = 0.25f + (float)rng.NextDouble() * 0.22f,
                                    startColor = k % 2 == 0 ? new Color32(255, 240, 175, 255) : new Color32(255, 190, 80, 255),
                                };
                                s.FuseSparks.Emit(burstEmit, 1);
                            }
                        }

                        s.NextRocketIndex++;
                    }
                }

                if (s.NextRocketIndex >= s.Show.RocketCount)
                    s.FinishedSpawning = true;

                if (s.FinishedSpawning && s.AgeSeconds >= s.TotalDuration)
                {
                    DestroyShowObject(s);
                    _shows.RemoveAt(i);
                }
            }
        }

        private void TickRockets(
            float dt,
            Camera cam,
            Transform simSpace,
            float audioVolume,
            float lightIntensityMultiplier,
            bool speedOfSoundDelay,
            float particleScale)
        {
            for (int i = _rockets.Count - 1; i >= 0; i--)
            {
                ActiveRocket r = _rockets[i];
                if (r.Root == null)
                {
                    _rockets.RemoveAt(i);
                    continue;
                }

                if (simSpace != null && r.Root.transform.parent != simSpace)
                    r.Root.transform.SetParent(simSpace, worldPositionStays: true);

                // Keep Root anchored at Launch.OriginReal in shifting space so Local ParticleSystems never streak on origin shifts
                if (FireworkCoords.IsOriginReady && !FireworkCoords.IsOriginShifting)
                {
                    Vector3 anchorLocal = FireworkCoords.ToLocal(FireworkCoords.ToUnity(r.Launch.OriginReal));
                    r.Root.transform.position = anchorLocal;
                    r.Root.transform.rotation = Quaternion.identity;
                }

                if (r.Extinguished)
                {
                    r.ExtinguishedElapsed += dt;
                    if (r.ExtinguishedElapsed >= ParticleDrainSeconds)
                    {
                        DestroyRocketObject(r);
                        _rockets.RemoveAt(i);
                    }
                    continue;
                }

                r.AgeSeconds += dt;

                if (!r.Detonated)
                {
                    FireworkAscentSample ascent = FireworkBallistics.EvaluateAscent(r.Launch, r.AgeSeconds);
                    if (ascent.Quenched)
                    {
                        ExtinguishRocket(r);
                        continue;
                    }

                    if (ascent.Detonated)
                    {
                        TriggerDetonation(r, burstElapsed: Mathf.Max(0f, r.AgeSeconds - r.AscentDuration), playAudio: true, audioVolume, speedOfSoundDelay, particleScale);
                    }
                    else
                    {
                        Vector3 relPos = FireworkCoords.ToUnity(ascent.RealPosition) - FireworkCoords.ToUnity(r.Launch.OriginReal);
                        if (r.HeadPivot != null)
                            r.HeadPivot.localPosition = relPos;

                        EmitAscentTrailSparks(r, relPos, FireworkCoords.ToUnity(ascent.VelocityReal), dt);
                        r.PrevRelPos = relPos;

                        if (r.RocketLight != null)
                        {
                            r.RocketLight.transform.localPosition = relPos;
                            r.CurrentLightIntensity = 1.6f * ascent.TrailLuminosity * Mathf.Clamp(lightIntensityMultiplier, 0.1f, 3.0f);
                            r.RocketLight.intensity = r.CurrentLightIntensity;
                            r.RocketLight.range = 42f;
                        }
                        continue;
                    }
                }

                float burstAge = r.AgeSeconds - r.AscentDuration;
                if (burstAge >= r.BurstDuration)
                {
                    ExtinguishRocket(r);
                    continue;
                }

                // Trigger delayed secondary break (CrackleRainbow strobe or GrandFinale crossettes)
                float secondaryDelay = GetSecondaryStageDelay(r.Launch.Style);
                if (!r.SecondaryStageTriggered && secondaryDelay > 0f && burstAge >= secondaryDelay)
                {
                    r.SecondaryStageTriggered = true;
                    EmitSecondaryStage(r, burstAge - secondaryDelay, playAudio: true, audioVolume, speedOfSoundDelay, particleScale);
                }

                UpdateBurstCoronaAndLight(r, burstAge, cam, lightIntensityMultiplier);
            }
        }

        private ActiveRocket BuildRocketObject(
            in FireworkLaunchData launch,
            float initialAge,
            bool playSounds,
            float audioVolume,
            float lightIntensityMultiplier,
            bool speedOfSoundDelay,
            float particleScale)
        {
            GameObject root = null;
            try
            {
                Vector3 originReal = FireworkCoords.ToUnity(launch.OriginReal);
                Vector3 apexReal = FireworkCoords.ToUnity(FireworkBallistics.EvaluateApex(launch));
                Vector3 apexOffset = apexReal - originReal;

                root = new GameObject("NewYearRocket_" + launch.RocketUid);
                Transform simSpace = Refs.shiftingWorld;
                if (simSpace != null)
                    root.transform.SetParent(simSpace, false);
                root.transform.position = FireworkCoords.ToLocal(originReal);
                root.transform.rotation = Quaternion.identity;

                float ascentDur = FireworkPalette.AscentDurationSeconds(launch.Style);
                float burstDur = FireworkPalette.BurstDurationSeconds(launch.Style);

                // Rocket ascent head & comet tail
                var headPivot = new GameObject("HeadPivot");
                headPivot.transform.SetParent(root.transform, false);

                var cometStarPivot = new GameObject("CometStarPivot");
                cometStarPivot.transform.SetParent(headPivot.transform, false);
                BuildQuadChild("CometHalo", cometStarPivot.transform, _quadHaloMaterial, 1.35f, 1, Vector3.zero, out MeshRenderer cometHaloRend);
                BuildQuadChild("CometCore", cometStarPivot.transform, _quadCoreMaterial, 0.42f, 2, new Vector3(0f, 0f, -0.02f), out MeshRenderer cometCoreRend);

                FireworkRgb hotRgb = FireworkPalette.HotCoreRgb(launch.Style);
                FireworkRgb primaryRgb = FireworkPalette.PrimaryRgb(launch.Style);
                ApplyQuadColor(cometCoreRend, _quadCoreUsesTint, new Color(hotRgb.R, hotRgb.G, hotRgb.B, 1f));
                ApplyQuadColor(cometHaloRend, _quadHaloUsesTint, new Color(primaryRgb.R, primaryRgb.G, primaryRgb.B, 0.85f));

                ParticleSystem ascentPs = CreateAscentSparkSystem(root.transform);
                if (ascentPs != null)
                    ascentPs.Play();

                // Burst anchor sits stationary at apex offset inside Root (floating-origin safe!)
                var burstAnchor = new GameObject("BurstAnchor");
                burstAnchor.transform.SetParent(root.transform, false);
                burstAnchor.transform.localPosition = apexOffset;

                var coronaPivot = new GameObject("CoronaPivot");
                coronaPivot.transform.SetParent(burstAnchor.transform, false);
                GameObject coronaHaloGo = BuildQuadChild("CoronaHalo", coronaPivot.transform, _quadHaloMaterial, 3.5f, 1, Vector3.zero, out MeshRenderer coronaHaloRend);
                GameObject coronaCoreGo = BuildQuadChild("CoronaCore", coronaPivot.transform, _quadCoreMaterial, 1.2f, 2, new Vector3(0f, 0f, -0.02f), out MeshRenderer coronaCoreRend);
                coronaPivot.SetActive(false);

                var lightGo = new GameObject("FireworkLight");
                lightGo.transform.SetParent(root.transform, false);
                Light light = lightGo.AddComponent<Light>();
                light.type = LightType.Point;
                light.shadows = LightShadows.None;
                light.color = new Color(primaryRgb.R, primaryRgb.G, primaryRgb.B, 1f);
                light.range = PointLightBaseRangeMeters * FireworkPalette.LightRangeMultiplier(launch.Style);
                light.intensity = 0f;

                Vector3 windVec = new Vector3(launch.WindX * 0.25f, 0f, launch.WindZ * 0.25f);
                ParticleSystem mainBurstPs = CreateStarBurstSystem("MainStars", burstAnchor.transform, launch.Style, isSecondary: false, windVec, particleScale);
                ParticleSystem secondaryBurstPs = CreateStarBurstSystem("SecondaryStars", burstAnchor.transform, launch.Style, isSecondary: true, windVec, particleScale);
                ParticleSystem smokePs = CreateBurstSmokeSystem(burstAnchor.transform, new Color(primaryRgb.R, primaryRgb.G, primaryRgb.B, 0.28f), windVec);

                var active = new ActiveRocket
                {
                    Launch = launch,
                    AgeSeconds = initialAge,
                    AscentDuration = ascentDur,
                    BurstDuration = burstDur,
                    Detonated = false,
                    SecondaryStageTriggered = false,
                    Extinguished = false,
                    ApexOffset = apexOffset,
                    PatternSeed = unchecked((int)(launch.RocketUid ^ 0x51F2A93Du)),
                    TrailRngState = launch.RocketUid != 0u ? (launch.RocketUid ^ 0x9E3779B9u) : 1u,
                    PrevRelPos = Vector3.zero,
                    Root = root,
                    HeadPivot = headPivot.transform,
                    CometStarPivot = cometStarPivot.transform,
                    CometCoreRenderer = cometCoreRend,
                    CometHaloRenderer = cometHaloRend,
                    AscentParticles = ascentPs,
                    RocketLight = light,
                    BurstAnchor = burstAnchor.transform,
                    CoronaPivot = coronaPivot.transform,
                    CoronaCoreQuad = coronaCoreGo.transform,
                    CoronaHaloQuad = coronaHaloGo.transform,
                    CoronaCoreRenderer = coronaCoreRend,
                    CoronaHaloRenderer = coronaHaloRend,
                    MainBurstPs = mainBurstPs,
                    SecondaryBurstPs = secondaryBurstPs,
                    SmokePs = smokePs,
                };

                if (initialAge < ascentDur)
                {
                    FireworkAscentSample sample = FireworkBallistics.EvaluateAscent(launch, initialAge);
                    Vector3 relPos = FireworkCoords.ToUnity(sample.RealPosition) - originReal;
                    active.HeadPivot.localPosition = relPos;
                    active.PrevRelPos = relPos;
                    if (active.RocketLight != null)
                    {
                        active.RocketLight.transform.localPosition = relPos;
                        active.CurrentLightIntensity = 1.6f * sample.TrailLuminosity * Mathf.Clamp(lightIntensityMultiplier, 0.1f, 3.0f);
                        active.RocketLight.intensity = active.CurrentLightIntensity;
                        active.RocketLight.range = 42f;
                    }

                    if (playSounds && initialAge < 0.25f)
                    {
                        Vector3 muzzleWorld = FireworkCoords.ToLocal(originReal);
                        float delay = FireworkAudio.ComputeAcousticDelay(muzzleWorld, speedOfSoundDelay, _coop);
                        float pitch = 0.92f + ((launch.RocketUid & 0x3Fu) / 63f) * 0.22f;
                        FireworkAudio.PlayOneShot3D(FireworkAudio.GetMortarThumpClip(launch.RocketUid), muzzleWorld, audioVolume * 0.92f, 6f, 260f, pitch, delay, _coop, highPriority: false);
                        FireworkAudio.PlayOneShot3D(FireworkAudio.GetRocketWhistleClip(launch.RocketUid), muzzleWorld, audioVolume * 0.58f, 8f, 320f, pitch * 1.03f, delay + 0.04f, _coop, highPriority: false);
                    }
                }
                else
                {
                    // Catch up directly into burst bloom for late-joining crewmates
                    float burstElapsed = initialAge - ascentDur;
                    TriggerDetonation(active, burstElapsed, playAudio: false, audioVolume, speedOfSoundDelay, particleScale);
                    float secDelay = GetSecondaryStageDelay(launch.Style);
                    if (secDelay > 0f && burstElapsed >= secDelay)
                    {
                        active.SecondaryStageTriggered = true;
                        EmitSecondaryStage(active, burstElapsed - secDelay, playAudio: false, audioVolume, speedOfSoundDelay, particleScale);
                    }
                    Camera cam = FireworkCoords.ResolveActiveCamera(_coop);
                    UpdateBurstCoronaAndLight(active, burstElapsed, cam, lightIntensityMultiplier);
                }

                return active;
            }
            catch (Exception ex)
            {
                if (root != null)
                    UnityEngine.Object.Destroy(root);
                if (_logger != null)
                    _logger.LogWarning("[NewYearFireworks] Failed to spawn rocket visuals: " + ex.Message);
                return null;
            }
        }

        private void EmitAscentTrailSparks(ActiveRocket r, Vector3 relPos, Vector3 vel, float dt)
        {
            if (r.AscentParticles == null || dt <= 0f)
                return;

            r.LastTrailSparkCarry += dt * 75f;
            int emitCount = Mathf.Min(12, Mathf.FloorToInt(r.LastTrailSparkCarry));
            r.LastTrailSparkCarry -= emitCount;
            if (emitCount <= 0)
                return;

            if (r.TrailRngState == 0u) r.TrailRngState = 1u;
            Vector3 backDir = vel.sqrMagnitude > 1f ? -vel.normalized : Vector3.down;

            for (int i = 0; i < emitCount; i++)
            {
                Vector3 sparkBase = Vector3.Lerp(r.PrevRelPos, relPos, (i + 0.5f) / emitCount);
                Vector3 jitter = new Vector3(
                    NextFloat(ref r.TrailRngState) * 2.0f - 1.0f,
                    NextFloat(ref r.TrailRngState) * 2.0f - 1.0f,
                    NextFloat(ref r.TrailRngState) * 2.0f - 1.0f) * 2.2f;

                var ep = new ParticleSystem.EmitParams
                {
                    position = sparkBase + jitter * 0.04f,
                    velocity = backDir * (6.5f + NextFloat(ref r.TrailRngState) * 5.0f) + jitter,
                    startSize = 0.22f + NextFloat(ref r.TrailRngState) * 0.20f,
                    startLifetime = 0.30f + NextFloat(ref r.TrailRngState) * 0.32f,
                    startColor = NextFloat(ref r.TrailRngState) < 0.35f
                        ? new Color32(255, 248, 220, 255)
                        : new Color32(255, 185, 82, 235),
                };
                r.AscentParticles.Emit(ep, 1);
            }
        }

        private static float NextFloat(ref uint state)
        {
            uint x = state == 0u ? 1u : state;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            state = x;
            return (x & 0x00FFFFFFu) / 16777216.0f;
        }

        private void TriggerDetonation(
            ActiveRocket r,
            float burstElapsed,
            bool playAudio,
            float audioVolume,
            bool speedOfSoundDelay,
            float particleScale)
        {
            r.Detonated = true;

            if (r.HeadPivot != null)
                r.HeadPivot.gameObject.SetActive(false);

            if (r.CoronaPivot != null)
                r.CoronaPivot.gameObject.SetActive(true);

            if (r.RocketLight != null && r.BurstAnchor != null)
            {
                r.RocketLight.transform.localPosition = r.BurstAnchor.localPosition;
                r.RocketLight.range = PointLightBaseRangeMeters * FireworkPalette.LightRangeMultiplier(r.Launch.Style);
            }

            float simElapsed = Mathf.Min(Mathf.Max(0f, burstElapsed), 6.0f);

            if (r.MainBurstPs != null)
            {
                r.MainBurstPs.Play();
                EmitPrimaryBurstPattern(r, particleScale);
                if (simElapsed > 0.03f)
                    r.MainBurstPs.Simulate(simElapsed, withChildren: false, restart: false, fixedTimeStep: true);
                r.MainBurstPs.Play();
            }

            if (r.SecondaryBurstPs != null && HasImmediateSecondaryLayer(r.Launch.Style))
            {
                r.SecondaryBurstPs.Play();
                EmitImmediateSecondaryPattern(r, particleScale);
                if (simElapsed > 0.03f)
                    r.SecondaryBurstPs.Simulate(simElapsed, withChildren: false, restart: false, fixedTimeStep: true);
                r.SecondaryBurstPs.Play();
            }

            if (r.SmokePs != null)
            {
                r.SmokePs.Play();
                FireworkRgb pRgb = FireworkPalette.PrimaryRgb(r.Launch.Style);
                EmitBurstSmoke(r.SmokePs, r.Launch.RocketUid, new Color(pRgb.R, pRgb.G, pRgb.B, 1f));
                if (simElapsed > 0.03f)
                    r.SmokePs.Simulate(simElapsed, withChildren: false, restart: false, fixedTimeStep: true);
                r.SmokePs.Play();
            }

            if (playAudio && r.BurstAnchor != null)
            {
                Vector3 burstWorldPos = r.BurstAnchor.position;
                float delay = FireworkAudio.ComputeAcousticDelay(burstWorldPos, speedOfSoundDelay, _coop);
                float pitch = 0.88f + ((r.Launch.RocketUid & 0x1Fu) / 31f) * 0.24f;
                float boomScale = r.Launch.Style == FireworkStyle.GrandFinale ? 1.0f : 0.88f;
                FireworkAudio.PlayOneShot3D(FireworkAudio.GetBurstBoomClip(r.Launch.RocketUid), burstWorldPos, audioVolume * boomScale, 25f, 1600f, pitch, delay, _coop, highPriority: true);
            }
        }

        private void EmitSecondaryStage(
            ActiveRocket r,
            float stageElapsed,
            bool playAudio,
            float audioVolume,
            bool speedOfSoundDelay,
            float particleScale)
        {
            if (r.SecondaryBurstPs == null)
                return;

            var rng = new System.Random(unchecked(r.PatternSeed + 9973));
            float scale = Mathf.Clamp(particleScale, 0.5f, 2.0f);

            r.SecondaryBurstPs.Play();

            if (r.Launch.Style == FireworkStyle.CrackleRainbow)
            {
                for (int i = 0; i < 105; i++)
                {
                    Vector3 dir = RandomUnitVector(rng);
                    float dist = 6.0f + (float)rng.NextDouble() * 20.0f;
                    float spd = 8.0f + (float)rng.NextDouble() * 8.0f;
                    Color32 col = (i % 3 == 0)
                        ? new Color32(255, 255, 240, 255)
                        : new Color32(255, 212, 115, 255);

                    var ep = new ParticleSystem.EmitParams
                    {
                        position = dir * dist,
                        velocity = dir * spd,
                        startSize = (0.50f + (float)rng.NextDouble() * 0.35f) * scale,
                        startLifetime = 0.45f + (float)rng.NextDouble() * 0.65f,
                        startColor = col,
                    };
                    r.SecondaryBurstPs.Emit(ep, 1);
                }

                if (playAudio && r.BurstAnchor != null)
                {
                    Vector3 burstWorldPos = r.BurstAnchor.position;
                    float delay = FireworkAudio.ComputeAcousticDelay(burstWorldPos, speedOfSoundDelay, _coop);
                    FireworkAudio.PlayOneShot3D(FireworkAudio.GetCrackleClip(r.Launch.RocketUid), burstWorldPos, audioVolume * 0.85f, 22f, 1200f, 1.04f, delay, _coop, highPriority: true);
                }
            }
            else if (r.Launch.Style == FireworkStyle.GrandFinale)
            {
                // 8 Crossette sub-bursts arranged around a tilted 22 m ring
                const int subBursts = 8;
                const int starsPerSub = 24;
                Quaternion ringTilt = Quaternion.Euler(22f, (r.Launch.RocketUid % 360u), 14f);

                for (int b = 0; b < subBursts; b++)
                {
                    float angle = (b / (float)subBursts) * Mathf.PI * 2f;
                    Vector3 center = ringTilt * new Vector3(Mathf.Cos(angle) * 22.0f, Mathf.Sin(angle * 2f) * 4.5f, Mathf.Sin(angle) * 22.0f);
                    Color32 subColor = ChooseFestiveCrossetteColor(b);

                    for (int s = 0; s < starsPerSub; s++)
                    {
                        Vector3 dir = FibonacciSphereDirection(s, starsPerSub, rng, 0.08f);
                        float spd = 20.0f + (float)rng.NextDouble() * 5.0f;
                        var ep = new ParticleSystem.EmitParams
                        {
                            position = center,
                            velocity = dir * spd,
                            startSize = (0.78f + (float)rng.NextDouble() * 0.32f) * scale,
                            startLifetime = 1.9f + (float)rng.NextDouble() * 0.7f,
                            startColor = s % 5 == 0 ? new Color32(255, 250, 232, 255) : subColor,
                        };
                        r.SecondaryBurstPs.Emit(ep, 1);
                    }
                }

                if (playAudio && r.BurstAnchor != null)
                {
                    Vector3 burstWorldPos = r.BurstAnchor.position;
                    float delay = FireworkAudio.ComputeAcousticDelay(burstWorldPos, speedOfSoundDelay, _coop);
                    FireworkAudio.PlayOneShot3D(FireworkAudio.GetBurstBoomClip(r.Launch.RocketUid + 1u), burstWorldPos, audioVolume * 0.78f, 25f, 1600f, 1.18f, delay, _coop, highPriority: true);
                    FireworkAudio.PlayOneShot3D(FireworkAudio.GetCrackleClip(r.Launch.RocketUid), burstWorldPos, audioVolume * 0.90f, 22f, 1300f, 0.96f, delay + 0.08f, _coop, highPriority: true);
                }
            }

            float simStage = Mathf.Min(Mathf.Max(0f, stageElapsed), 6.0f);
            if (simStage > 0.03f)
                r.SecondaryBurstPs.Simulate(simStage, withChildren: false, restart: false, fixedTimeStep: true);
            r.SecondaryBurstPs.Play();
        }

        private void EmitPrimaryBurstPattern(ActiveRocket r, float particleScale)
        {
            var rng = new System.Random(r.PatternSeed);
            float scale = Mathf.Clamp(particleScale, 0.5f, 2.0f);

            switch (r.Launch.Style)
            {
                case FireworkStyle.ChrysanthemumGold:
                    EmitSpherePattern(
                        r.MainBurstPs, rng, count: 152, speedMin: 42f, speedMax: 48f,
                        sizeMin: 0.95f * scale, sizeMax: 1.38f * scale,
                        lifeMin: 2.8f, lifeMax: 3.6f,
                        primary: new Color32(255, 206, 72, 255),
                        secondary: new Color32(255, 146, 36, 255),
                        accent: new Color32(255, 248, 214, 255),
                        jitter: 0.07f);
                    break;

                case FireworkStyle.PeonyFestive:
                    EmitSpherePattern(
                        r.MainBurstPs, rng, count: 126, speedMin: 44f, speedMax: 50f,
                        sizeMin: 0.98f * scale, sizeMax: 1.40f * scale,
                        lifeMin: 2.5f, lifeMax: 3.2f,
                        primary: new Color32(255, 42, 68, 255),
                        secondary: new Color32(255, 214, 78, 255),
                        accent: new Color32(255, 232, 238, 255),
                        jitter: 0.08f);
                    break;

                case FireworkStyle.WillowSilver:
                    EmitSpherePattern(
                        r.MainBurstPs, rng, count: 112, speedMin: 34f, speedMax: 42f,
                        sizeMin: 0.80f * scale, sizeMax: 1.18f * scale,
                        lifeMin: 3.9f, lifeMax: 4.9f,
                        primary: new Color32(255, 224, 156, 255),
                        secondary: new Color32(220, 234, 255, 255),
                        accent: new Color32(255, 246, 224, 255),
                        jitter: 0.12f);
                    break;

                case FireworkStyle.FrostStar:
                    EmitFrostStarShape(r.MainBurstPs, rng, r.Launch.RocketUid, scale);
                    break;

                case FireworkStyle.CrackleRainbow:
                    EmitRainbowSpherePattern(r.MainBurstPs, rng, count: 145, scale: scale);
                    break;

                case FireworkStyle.GrandFinale:
                    EmitSpherePattern(
                        r.MainBurstPs, rng, count: 174, speedMin: 50f, speedMax: 56f,
                        sizeMin: 1.15f * scale, sizeMax: 1.60f * scale,
                        lifeMin: 3.3f, lifeMax: 4.2f,
                        primary: new Color32(255, 62, 46, 255),
                        secondary: new Color32(255, 214, 72, 255),
                        accent: new Color32(255, 246, 210, 255),
                        jitter: 0.07f);
                    break;
            }
        }

        private void EmitImmediateSecondaryPattern(ActiveRocket r, float particleScale)
        {
            var rng = new System.Random(unchecked(r.PatternSeed + 3137));
            float scale = Mathf.Clamp(particleScale, 0.5f, 2.0f);

            if (r.Launch.Style == FireworkStyle.ChrysanthemumGold)
            {
                EmitSpherePattern(
                    r.SecondaryBurstPs, rng, count: 36, speedMin: 18f, speedMax: 24f,
                    sizeMin: 0.72f * scale, sizeMax: 1.02f * scale,
                    lifeMin: 1.6f, lifeMax: 2.3f,
                    primary: new Color32(255, 252, 232, 255),
                    secondary: new Color32(255, 220, 120, 255),
                    accent: new Color32(255, 255, 255, 255),
                    jitter: 0.14f);
            }
            else if (r.Launch.Style == FireworkStyle.PeonyFestive)
            {
                EmitSpherePattern(
                    r.SecondaryBurstPs, rng, count: 68, speedMin: 24f, speedMax: 28f,
                    sizeMin: 0.85f * scale, sizeMax: 1.18f * scale,
                    lifeMin: 2.2f, lifeMax: 2.9f,
                    primary: new Color32(42, 250, 124, 255),
                    secondary: new Color32(140, 255, 195, 255),
                    accent: new Color32(232, 255, 240, 255),
                    jitter: 0.07f);
            }
            else if (r.Launch.Style == FireworkStyle.WillowSilver)
            {
                EmitSpherePattern(
                    r.SecondaryBurstPs, rng, count: 36, speedMin: 15f, speedMax: 21f,
                    sizeMin: 0.62f * scale, sizeMax: 0.92f * scale,
                    lifeMin: 3.4f, lifeMax: 4.5f,
                    primary: new Color32(236, 244, 255, 255),
                    secondary: new Color32(255, 232, 180, 255),
                    accent: new Color32(255, 255, 255, 255),
                    jitter: 0.16f);
            }
            else if (r.Launch.Style == FireworkStyle.FrostStar)
            {
                // Tilted icy Saturn ring + warm golden center
                Quaternion planeRot = ComputeStarOrientation(r.Launch.RocketUid);
                const int ringCount = 56;
                for (int i = 0; i < ringCount; i++)
                {
                    float a = (i / (float)ringCount) * Mathf.PI * 2f;
                    Vector3 localDir = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
                    Vector3 worldDir = (planeRot * localDir).normalized;
                    float spd = 41.0f + (float)rng.NextDouble() * 2.0f;

                    var ep = new ParticleSystem.EmitParams
                    {
                        position = worldDir * 0.4f,
                        velocity = worldDir * spd,
                        startSize = (0.86f + (float)rng.NextDouble() * 0.22f) * scale,
                        startLifetime = 2.9f + (float)rng.NextDouble() * 0.5f,
                        startColor = (i % 4 == 0) ? new Color32(228, 250, 255, 255) : new Color32(72, 184, 255, 255),
                    };
                    r.SecondaryBurstPs.Emit(ep, 1);
                }

                for (int c = 0; c < 24; c++)
                {
                    Vector3 dir = FibonacciSphereDirection(c, 24, rng, 0.10f);
                    var ep = new ParticleSystem.EmitParams
                    {
                        position = dir * 0.2f,
                        velocity = dir * (12.0f + (float)rng.NextDouble() * 5.0f),
                        startSize = (0.72f + (float)rng.NextDouble() * 0.24f) * scale,
                        startLifetime = 1.8f + (float)rng.NextDouble() * 0.6f,
                        startColor = new Color32(255, 224, 128, 255),
                    };
                    r.SecondaryBurstPs.Emit(ep, 1);
                }
            }
        }

        private static void EmitFrostStarShape(ParticleSystem ps, System.Random rng, uint uid, float scale)
        {
            Quaternion rot = ComputeStarOrientation(uid);

            // Build 10 vertices of a 5-pointed star in XY plane
            const int numVerts = 10;
            Vector3[] verts = new Vector3[numVerts];
            for (int v = 0; v < numVerts; v++)
            {
                float angle = (v / (float)numVerts) * Mathf.PI * 2f + Mathf.PI * 0.5f;
                float radius = (v % 2 == 0) ? 1.00f : 0.40f;
                verts[v] = new Vector3(Mathf.Cos(angle) * radius, Mathf.Sin(angle) * radius, 0f);
            }

            const int samplesPerEdge = 9;
            for (int v = 0; v < numVerts; v++)
            {
                Vector3 a = verts[v];
                Vector3 b = verts[(v + 1) % numVerts];
                for (int s = 0; s < samplesPerEdge; s++)
                {
                    float t = s / (float)samplesPerEdge;
                    Vector3 localP = Vector3.Lerp(a, b, t);
                    Vector3 worldVec = rot * localP;
                    float spd = 36.0f + (float)rng.NextDouble() * 2.0f;

                    Color32 col = (s == 0 && (v % 2 == 0))
                        ? new Color32(255, 255, 255, 255)
                        : (t < 0.5f ? new Color32(150, 236, 255, 255) : new Color32(232, 248, 255, 255));

                    var ep = new ParticleSystem.EmitParams
                    {
                        position = worldVec * 0.25f,
                        velocity = worldVec * spd,
                        startSize = (0.92f + (float)rng.NextDouble() * 0.24f) * scale,
                        startLifetime = 2.8f + (float)rng.NextDouble() * 0.5f,
                        startColor = col,
                    };
                    ps.Emit(ep, 1);
                }
            }
        }

        private static Quaternion ComputeStarOrientation(uint uid)
        {
            float pitch = -38f + ((uid & 0x3Fu) / 63f) * 20f; // tilted toward deck observers!
            float yaw = ((uid >> 6) % 360u);
            float roll = ((uid >> 14) % 45u) - 22.5f;
            return Quaternion.Euler(pitch, yaw, roll);
        }

        private static void EmitSpherePattern(
            ParticleSystem ps,
            System.Random rng,
            int count,
            float speedMin,
            float speedMax,
            float sizeMin,
            float sizeMax,
            float lifeMin,
            float lifeMax,
            Color32 primary,
            Color32 secondary,
            Color32 accent,
            float jitter)
        {
            for (int i = 0; i < count; i++)
            {
                Vector3 dir = FibonacciSphereDirection(i, count, rng, jitter);
                float spd = Mathf.Lerp(speedMin, speedMax, (float)rng.NextDouble());
                float sz = Mathf.Lerp(sizeMin, sizeMax, (float)rng.NextDouble());
                float life = Mathf.Lerp(lifeMin, lifeMax, (float)rng.NextDouble());

                Color32 col;
                if (i % 7 == 0) col = accent;
                else if (i % 3 == 0) col = secondary;
                else col = primary;

                var ep = new ParticleSystem.EmitParams
                {
                    position = dir * 0.25f,
                    velocity = dir * spd,
                    startSize = sz,
                    startLifetime = life,
                    startColor = col,
                };
                ps.Emit(ep, 1);
            }
        }

        private static void EmitRainbowSpherePattern(ParticleSystem ps, System.Random rng, int count, float scale)
        {
            Color32[] rainbow =
            {
                new Color32(255, 52, 72, 255),
                new Color32(255, 198, 48, 255),
                new Color32(48, 255, 128, 255),
                new Color32(58, 214, 255, 255),
                new Color32(236, 92, 255, 255),
                new Color32(255, 118, 42, 255),
            };

            for (int i = 0; i < count; i++)
            {
                Vector3 dir = FibonacciSphereDirection(i, count, rng, 0.08f);
                float spd = Mathf.Lerp(40f, 46f, (float)rng.NextDouble());
                var ep = new ParticleSystem.EmitParams
                {
                    position = dir * 0.25f,
                    velocity = dir * spd,
                    startSize = Mathf.Lerp(0.92f, 1.32f, (float)rng.NextDouble()) * scale,
                    startLifetime = Mathf.Lerp(2.3f, 3.1f, (float)rng.NextDouble()),
                    startColor = rainbow[i % rainbow.Length],
                };
                ps.Emit(ep, 1);
            }
        }

        private static Color32 ChooseFestiveCrossetteColor(int index)
        {
            switch (index % 4)
            {
                case 0: return new Color32(255, 212, 64, 255);
                case 1: return new Color32(255, 54, 72, 255);
                case 2: return new Color32(46, 250, 134, 255);
                default: return new Color32(92, 224, 255, 255);
            }
        }

        private static Vector3 FibonacciSphereDirection(int index, int total, System.Random rng, float jitter)
        {
            const float goldenAngle = 2.39996323f;
            float y = 1f - (2f * (index + 0.5f)) / Mathf.Max(1, total);
            float radius = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
            float theta = index * goldenAngle;

            Vector3 dir = new Vector3(Mathf.Cos(theta) * radius, y, Mathf.Sin(theta) * radius);
            if (jitter > 0f)
            {
                dir += new Vector3(
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0),
                    (float)(rng.NextDouble() * 2.0 - 1.0)) * jitter;
            }
            return dir.sqrMagnitude > 1e-5f ? dir.normalized : Vector3.up;
        }

        private static Vector3 RandomUnitVector(System.Random rng)
        {
            float z = (float)(rng.NextDouble() * 2.0 - 1.0);
            float a = (float)(rng.NextDouble() * Math.PI * 2.0);
            float r = Mathf.Sqrt(Mathf.Max(0f, 1f - z * z));
            return new Vector3(Mathf.Cos(a) * r, z, Mathf.Sin(a) * r);
        }

        private static void EmitBurstSmoke(ParticleSystem smokePs, uint seed, Color tint)
        {
            var rng = new System.Random(unchecked((int)(seed ^ 0x19B35C11u)));
            Color32 col = new Color32(
                (byte)Mathf.RoundToInt(Mathf.Lerp(0.75f, tint.r, 0.35f) * 255f),
                (byte)Mathf.RoundToInt(Mathf.Lerp(0.76f, tint.g, 0.35f) * 255f),
                (byte)Mathf.RoundToInt(Mathf.Lerp(0.78f, tint.b, 0.35f) * 255f),
                64);
            for (int i = 0; i < 10; i++)
            {
                Vector3 dir = RandomUnitVector(rng);
                var ep = new ParticleSystem.EmitParams
                {
                    position = dir * 1.4f,
                    velocity = dir * (2.5f + (float)rng.NextDouble() * 2.0f),
                    startSize = 5.5f + (float)rng.NextDouble() * 3.5f,
                    startLifetime = 2.2f + (float)rng.NextDouble() * 1.4f,
                    startColor = col,
                };
                smokePs.Emit(ep, 1);
            }
        }

        private void UpdateBurstCoronaAndLight(ActiveRocket r, float burstAge, Camera cam, float lightIntensityMultiplier)
        {
            FireworkRgb primary = FireworkPalette.PrimaryRgb(r.Launch.Style);
            FireworkRgb secondary = FireworkPalette.SecondaryRgb(r.Launch.Style);
            FireworkRgb hot = FireworkPalette.HotCoreRgb(r.Launch.Style);

            // Initial flash over 0.40s + secondary break flash if triggered + glowing haze across burn
            float initialFlash = burstAge < 0.42f ? Mathf.Pow(1f - Mathf.Clamp01(burstAge / 0.42f), 1.6f) : 0f;

            float secondaryFlash = 0f;
            float secDelay = GetSecondaryStageDelay(r.Launch.Style);
            if (secDelay > 0f && burstAge >= secDelay && burstAge < secDelay + 0.45f)
            {
                secondaryFlash = Mathf.Pow(1f - Mathf.Clamp01((burstAge - secDelay) / 0.45f), 1.7f) * 0.85f;
            }

            float dist = (cam != null && r.BurstAnchor != null)
                ? Vector3.Distance(cam.transform.position, r.BurstAnchor.position)
                : 60f;
            float distT = Mathf.Clamp01((dist - 220f) / 1400f);
            float lingerScale = Mathf.Lerp(0.14f, 0.62f, distT);

            float normalizedLife = Mathf.Clamp01(burstAge / Mathf.Max(0.1f, r.BurstDuration));
            float lingerGlow = Mathf.Pow(1f - normalizedLife, 1.35f) * lingerScale;
            float flicker = 0.86f + 0.14f * Mathf.Sin(burstAge * 33f + (r.Launch.RocketUid & 0xFFu));

            float glowLum = Mathf.Clamp01(Mathf.Max(initialFlash, secondaryFlash) + lingerGlow * flicker);
            r.CurrentGlowLuminosity = glowLum;

            float coronaAlpha = Mathf.Clamp01(glowLum * 0.88f);
            float haloMix = secondaryFlash > initialFlash ? 0.55f : 0f;
            Color haloColor = new Color(
                Mathf.Lerp(primary.R, secondary.R, haloMix),
                Mathf.Lerp(primary.G, secondary.G, haloMix),
                Mathf.Lerp(primary.B, secondary.B, haloMix),
                coronaAlpha * 0.72f);
            Color coreColor = new Color(hot.R, hot.G, hot.B, Mathf.Clamp01(initialFlash * 1.15f + secondaryFlash * 0.90f));

            ApplyQuadColor(r.CoronaCoreRenderer, _quadCoreUsesTint, coreColor);
            ApplyQuadColor(r.CoronaHaloRenderer, _quadHaloUsesTint, haloColor);

            float lightWave = initialFlash * 5.8f + secondaryFlash * 4.5f + Mathf.Pow(1f - normalizedLife, 1.35f) * flicker * 1.35f;
            float lightIntensity = lightWave * Mathf.Clamp(lightIntensityMultiplier, 0.1f, 3.0f);
            r.CurrentLightIntensity = lightIntensity;

            if (r.RocketLight != null && r.BurstAnchor != null)
            {
                r.RocketLight.enabled = dist <= PointLightMaxRangeMeters && lightIntensity > 0.01f;
                if (r.RocketLight.enabled)
                {
                    r.RocketLight.intensity = lightIntensity;
                    r.RocketLight.color = Color.Lerp(
                        new Color(primary.R, primary.G, primary.B, 1f),
                        new Color(secondary.R, secondary.G, secondary.B, 1f),
                        0.25f + 0.45f * secondaryFlash);
                }
            }
        }

        private static float GetSecondaryStageDelay(FireworkStyle style)
        {
            if (style == FireworkStyle.CrackleRainbow) return 0.55f;
            if (style == FireworkStyle.GrandFinale) return 0.52f;
            return -1f;
        }

        private static bool HasImmediateSecondaryLayer(FireworkStyle style)
        {
            return style == FireworkStyle.ChrysanthemumGold ||
                   style == FireworkStyle.PeonyFestive ||
                   style == FireworkStyle.WillowSilver ||
                   style == FireworkStyle.FrostStar;
        }

        private void ResolveShowWorldPose(in FireworkShowData show, out Vector3 worldPos, out Quaternion worldRot, out bool boatPoseResolved)
        {
            if (show.FromBoat && FireworkCoords.TryToBoatWorldPose(
                    _coop,
                    show.FromBoat,
                    show.BoatIndex,
                    FireworkCoords.ToUnity(show.BoatLocalPos),
                    show.YawDeg,
                    out worldPos,
                    out worldRot))
            {
                boatPoseResolved = true;
                return;
            }

            boatPoseResolved = false;
            worldPos = FireworkCoords.ToLocal(FireworkCoords.ToUnity(show.OriginReal));
            worldRot = Quaternion.Euler(0f, show.YawDeg, 0f);
        }

        private static FireworkLaunchData BuildShowChildLaunch(
            in FireworkShowData show,
            uint childUid,
            FireworkStyle childStyle,
            float fireAtSec,
            float yawOffsetDeg,
            float pitchDeg,
            FireworkVec3 localMuzzle,
            Vector3 crateWorldPos,
            Quaternion crateWorldRot)
        {
            Vector3 muzzleWorldPos = crateWorldPos + (crateWorldRot * FireworkCoords.ToUnity(localMuzzle));
            Vector3 muzzleRealPos = FireworkCoords.ToReal(muzzleWorldPos);
            float crateWorldYawDeg = crateWorldRot.eulerAngles.y;

            return FireworkProtocol.SanitizeLaunch(new FireworkLaunchData
            {
                RocketUid = childUid,
                Style = childStyle,
                FromBoat = show.FromBoat,
                BoatIndex = show.BoatIndex,
                FiredAtUtcMs = show.StartedAtUtcMs + (long)Math.Round(fireAtSec * 1000.0),
                OriginReal = FireworkCoords.FromUnity(muzzleRealPos),
                Direction = FireworkShowChoreographer.BuildLaunchDirection(crateWorldYawDeg, yawOffsetDeg, pitchDeg),
                WindX = show.WindX,
                WindZ = show.WindZ,
            });
        }

        private static void ExtinguishRocket(ActiveRocket r)
        {
            r.Extinguished = true;
            r.ExtinguishedElapsed = 0f;
            r.CurrentGlowLuminosity = 0f;
            r.CurrentLightIntensity = 0f;

            if (r.RocketLight != null)
                r.RocketLight.enabled = false;
            if (r.HeadPivot != null)
                r.HeadPivot.gameObject.SetActive(false);
            if (r.CoronaPivot != null)
                r.CoronaPivot.gameObject.SetActive(false);
        }

        private void EnsureRocketCapacity()
        {
            while (_rockets.Count >= MaxConcurrentRockets)
            {
                int victim = -1;
                for (int i = 0; i < _rockets.Count; i++)
                {
                    if (_rockets[i].Extinguished)
                    {
                        victim = i;
                        break;
                    }
                }
                if (victim < 0) victim = 0;
                DestroyRocketObject(_rockets[victim]);
                _rockets.RemoveAt(victim);
            }
        }

        private void EnsureShowCapacity()
        {
            while (_shows.Count >= MaxConcurrentShows)
            {
                int victim = -1;
                for (int i = 0; i < _shows.Count; i++)
                {
                    if (_shows[i].FinishedSpawning)
                    {
                        victim = i;
                        break;
                    }
                }
                if (victim < 0) victim = 0;
                DestroyShowObject(_shows[victim]);
                _shows.RemoveAt(victim);
            }
        }

        private static void DestroyRocketObject(ActiveRocket r)
        {
            if (r == null) return;
            if (r.Root != null)
            {
                UnityEngine.Object.Destroy(r.Root);
                r.Root = null;
            }
        }

        private static void DestroyShowObject(ActiveShow s)
        {
            if (s == null) return;
            if (s.FuseAudio != null && s.FuseAudio.isPlaying)
                s.FuseAudio.Stop();
            if (s.CrateRoot != null)
            {
                UnityEngine.Object.Destroy(s.CrateRoot);
                s.CrateRoot = null;
            }
        }

        private void ApplyQuadColor(MeshRenderer renderer, bool usesTintColor, Color color)
        {
            if (renderer == null || _propBlock == null)
                return;

            _propBlock.Clear();
            if (usesTintColor)
            {
                // Legacy Particles/Additive multiplies by 2.0 * _TintColor
                _propBlock.SetColor(TintColorPropId, new Color(color.r * 0.55f, color.g * 0.55f, color.b * 0.55f, Mathf.Clamp01(color.a)));
            }
            else
            {
                _propBlock.SetColor(ColorPropId, color);
            }
            renderer.SetPropertyBlock(_propBlock);
        }

        private GameObject BuildQuadChild(
            string name,
            Transform parent,
            Material mat,
            float scale,
            int sortingOrder,
            Vector3 localPos,
            out MeshRenderer renderer)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = new Vector3(scale, scale, 1f);
            go.AddComponent<MeshFilter>().sharedMesh = _quadMesh;
            renderer = go.AddComponent<MeshRenderer>();
            if (mat != null)
                renderer.sharedMaterial = mat;
            renderer.sortingOrder = sortingOrder;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            return go;
        }

        private ParticleSystem CreateFuseSparkSystem(Transform parent)
        {
            var go = new GameObject("FuseSparks");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(0f, 0.37f, 0f);

            ParticleSystem ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;
            main.loop = true;
            main.duration = 1.0f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.22f, 0.45f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(1.4f, 3.6f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.08f, 0.18f);
            main.startColor = new ParticleSystem.MinMaxGradient(new Color(1.0f, 0.82f, 0.36f, 1.0f));
            main.gravityModifier = new ParticleSystem.MinMaxCurve(0.45f);
            main.maxParticles = 64;

            var emission = ps.emission;
            emission.enabled = true;
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(42f);

            var shape = ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = 32f;
            shape.radius = 0.02f;
            shape.rotation = new Vector3(-90f, 0f, 0f);

            var col = ps.colorOverLifetime;
            col.enabled = true;
            col.color = new ParticleSystem.MinMaxGradient(_starAlphaGradient);

            var rend = go.GetComponent<ParticleSystemRenderer>();
            if (rend != null)
            {
                if (_ascentParticleMaterial != null)
                    rend.sharedMaterial = _ascentParticleMaterial;
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
            return ps;
        }

        private ParticleSystem CreateAscentSparkSystem(Transform parent)
        {
            var go = new GameObject("AscentSparks");
            go.transform.SetParent(parent, false);

            ParticleSystem ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;
            main.loop = false;
            main.duration = 4.0f;
            main.gravityModifier = new ParticleSystem.MinMaxCurve(0.28f);
            main.maxParticles = 320;

            var emission = ps.emission;
            emission.enabled = false;

            var col = ps.colorOverLifetime;
            col.enabled = true;
            col.color = new ParticleSystem.MinMaxGradient(_starAlphaGradient);

            var sz = ps.sizeOverLifetime;
            sz.enabled = true;
            sz.size = new ParticleSystem.MinMaxCurve(1f, _starSizeCurve);

            var rend = go.GetComponent<ParticleSystemRenderer>();
            if (rend != null)
            {
                if (_ascentParticleMaterial != null)
                    rend.sharedMaterial = _ascentParticleMaterial;
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
            return ps;
        }

        private ParticleSystem CreateStarBurstSystem(
            string name,
            Transform parent,
            FireworkStyle style,
            bool isSecondary,
            Vector3 windForce,
            float particleScale)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);

            ParticleSystem ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;
            main.loop = false;
            main.duration = 6.0f;
            main.maxParticles = 320;

            bool willow = style == FireworkStyle.WillowSilver;
            bool frost = style == FireworkStyle.FrostStar;
            bool crackle = isSecondary && style == FireworkStyle.CrackleRainbow;

            float grav = willow ? 0.68f : (frost ? 0.16f : (crackle ? 0.35f : 0.32f));
            main.gravityModifier = new ParticleSystem.MinMaxCurve(grav);

            var emission = ps.emission;
            emission.enabled = false;

            // Frame-rate-independent aerodynamic drag slows stars crisply into wide sky blooms
            var limitVel = ps.limitVelocityOverLifetime;
            limitVel.enabled = true;
            limitVel.space = ParticleSystemSimulationSpace.Local;
            limitVel.limit = new ParticleSystem.MinMaxCurve(999f);
            limitVel.dampen = 0f;
            limitVel.drag = new ParticleSystem.MinMaxCurve(willow ? 1.25f : (frost ? 1.45f : (crackle ? 1.85f : 1.50f)));
            limitVel.multiplyDragByParticleVelocity = false;
            limitVel.multiplyDragByParticleSize = false;

            if (willow)
            {
                var noise = ps.noise;
                noise.enabled = true;
                noise.strength = new ParticleSystem.MinMaxCurve(0.45f);
                noise.frequency = 1.6f;
                noise.scrollSpeed = new ParticleSystem.MinMaxCurve(0.35f);
                noise.damping = true;
            }

            var force = ps.forceOverLifetime;
            force.enabled = true;
            force.space = ParticleSystemSimulationSpace.Local;
            force.x = new ParticleSystem.MinMaxCurve(windForce.x * (willow ? 1.45f : 0.90f));
            force.z = new ParticleSystem.MinMaxCurve(windForce.z * (willow ? 1.45f : 0.90f));

            var col = ps.colorOverLifetime;
            col.enabled = true;
            col.color = new ParticleSystem.MinMaxGradient(_starAlphaGradient);

            var sz = ps.sizeOverLifetime;
            sz.enabled = true;
            sz.size = new ParticleSystem.MinMaxCurve(1f, _starSizeCurve);

            // Luminous tapering ribbon trails on every pyrotechnic star
            var trails = ps.trails;
            trails.enabled = !crackle;
            trails.mode = ParticleSystemTrailMode.PerParticle;
            trails.worldSpace = false;
            trails.inheritParticleColor = true;
            trails.dieWithParticles = false;
            trails.sizeAffectsWidth = true;
            trails.sizeAffectsLifetime = false;
            trails.minVertexDistance = 0.25f;
            trails.textureMode = ParticleSystemTrailTextureMode.Stretch;
            trails.lifetime = new ParticleSystem.MinMaxCurve(willow ? 0.52f : (style == FireworkStyle.GrandFinale ? 0.36f : 0.28f));
            trails.widthOverTrail = new ParticleSystem.MinMaxCurve(0.55f * Mathf.Clamp(particleScale, 0.5f, 2.0f), _trailWidthCurve);
            trails.colorOverTrail = new ParticleSystem.MinMaxGradient(_trailColorGradient);

            var rend = go.GetComponent<ParticleSystemRenderer>();
            if (rend != null)
            {
                if (_starParticleMaterial != null)
                    rend.sharedMaterial = _starParticleMaterial;
                if (_trailRibbonMaterial != null)
                    rend.trailMaterial = _trailRibbonMaterial;
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
            return ps;
        }

        private ParticleSystem CreateBurstSmokeSystem(Transform parent, Color tint, Vector3 windForce)
        {
            var go = new GameObject("BurstSmoke");
            go.transform.SetParent(parent, false);

            ParticleSystem ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;
            main.loop = false;
            main.duration = 4.0f;
            main.startColor = new ParticleSystem.MinMaxGradient(new Color(
                Mathf.Lerp(0.75f, tint.r, 0.35f),
                Mathf.Lerp(0.76f, tint.g, 0.35f),
                Mathf.Lerp(0.78f, tint.b, 0.35f),
                0.24f));
            main.gravityModifier = new ParticleSystem.MinMaxCurve(-0.04f);
            main.maxParticles = 24;

            var emission = ps.emission;
            emission.enabled = false;

            var force = ps.forceOverLifetime;
            force.enabled = true;
            force.space = ParticleSystemSimulationSpace.Local;
            force.x = new ParticleSystem.MinMaxCurve(windForce.x * 1.1f);
            force.z = new ParticleSystem.MinMaxCurve(windForce.z * 1.1f);

            var sz = ps.sizeOverLifetime;
            sz.enabled = true;
            sz.size = new ParticleSystem.MinMaxCurve(1f, _smokeSizeCurve);

            var col = ps.colorOverLifetime;
            col.enabled = true;
            col.color = new ParticleSystem.MinMaxGradient(_smokeColorGradient);

            var rend = go.GetComponent<ParticleSystemRenderer>();
            if (rend != null)
            {
                if (_smokeMaterial != null)
                    rend.sharedMaterial = _smokeMaterial;
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
            return ps;
        }

        private void EnsureSharedAssets()
        {
            if (_assetsInitialized &&
                _quadMesh != null &&
                _crateMesh != null &&
                _quadCoreMaterial != null &&
                _quadHaloMaterial != null &&
                _starParticleMaterial != null &&
                _trailRibbonMaterial != null &&
                _crateMaterial != null)
            {
                return;
            }

            _additiveShader = Shader.Find("Legacy Shaders/Particles/Additive");
            if (_additiveShader == null) _additiveShader = Shader.Find("Particles/Additive");
            if (_additiveShader == null) _additiveShader = Shader.Find("Particles/Standard Unlit");
            if (_additiveShader == null) _additiveShader = Shader.Find("Sprites/Default");

            _alphaShader = Shader.Find("Sprites/Default");
            if (_alphaShader == null) _alphaShader = Shader.Find("Particles/Standard Unlit");

            _crateShader = Shader.Find("Standard");
            if (_crateShader == null) _crateShader = _alphaShader;

            if (_additiveShader == null)
                return;

            if (_propBlock == null)
                _propBlock = new MaterialPropertyBlock();

            if (_trailWidthCurve == null)
            {
                // Unity TrailModule maps t=0.0 to the head (particle) and t=1.0 to the tail
                _trailWidthCurve = new AnimationCurve(
                    new Keyframe(0.0f, 1.0f),
                    new Keyframe(0.45f, 0.58f),
                    new Keyframe(1.0f, 0.0f));
            }

            if (_trailColorGradient == null)
            {
                _trailColorGradient = new Gradient();
                _trailColorGradient.SetKeys(
                    new[]
                    {
                        new GradientColorKey(Color.white, 0.0f),
                        new GradientColorKey(new Color(1.0f, 0.78f, 0.50f), 1.0f),
                    },
                    new[]
                    {
                        new GradientAlphaKey(0.95f, 0.0f),
                        new GradientAlphaKey(0.48f, 0.48f),
                        new GradientAlphaKey(0.0f, 1.0f),
                    });
            }

            if (_starAlphaGradient == null)
            {
                _starAlphaGradient = new Gradient();
                _starAlphaGradient.SetKeys(
                    new[]
                    {
                        new GradientColorKey(Color.white, 0.0f),
                        new GradientColorKey(Color.white, 0.75f),
                        new GradientColorKey(new Color(1.0f, 0.85f, 0.72f), 1.0f),
                    },
                    new[]
                    {
                        new GradientAlphaKey(1.0f, 0.0f),
                        new GradientAlphaKey(0.96f, 0.65f),
                        new GradientAlphaKey(0.50f, 0.86f),
                        new GradientAlphaKey(0.0f, 1.0f),
                    });
            }

            if (_starSizeCurve == null)
            {
                _starSizeCurve = new AnimationCurve(
                    new Keyframe(0.0f, 1.15f),
                    new Keyframe(0.25f, 1.0f),
                    new Keyframe(0.85f, 0.65f),
                    new Keyframe(1.0f, 0.15f));
            }

            if (_smokeSizeCurve == null)
            {
                _smokeSizeCurve = new AnimationCurve(
                    new Keyframe(0.0f, 0.75f),
                    new Keyframe(1.0f, 2.4f));
            }

            if (_smokeColorGradient == null)
            {
                _smokeColorGradient = new Gradient();
                _smokeColorGradient.SetKeys(
                    new[] { new GradientColorKey(Color.white, 0.0f), new GradientColorKey(Color.white, 1.0f) },
                    new[]
                    {
                        new GradientAlphaKey(0.0f, 0.0f),
                        new GradientAlphaKey(0.85f, 0.15f),
                        new GradientAlphaKey(0.0f, 1.0f),
                    });
            }

            if (_quadMesh == null) _quadMesh = CreateUnitQuadMesh();
            if (_crateMesh == null) _crateMesh = CreateMortarCrateMesh();
            if (_starCoreTex == null) _starCoreTex = CreateStarCoreTexture(64);
            if (_haloTex == null) _haloTex = CreateRadialGlowTexture(64, sharpness: 1.65f);
            if (_trailRibbonTex == null) _trailRibbonTex = CreateTrailRibbonTexture(64, 32);
            if (_smokeTex == null) _smokeTex = CreateRadialGlowTexture(32, sharpness: 1.35f);
            if (_crateTex == null) _crateTex = CreateMortarCrateTexture(256);

            if (_quadCoreMaterial == null)
                _quadCoreMaterial = CreateAdditiveMaterial(_starCoreTex, 3003, out _quadCoreUsesTint);
            if (_quadHaloMaterial == null)
                _quadHaloMaterial = CreateAdditiveMaterial(_haloTex, 3001, out _quadHaloUsesTint);
            if (_starParticleMaterial == null)
                _starParticleMaterial = CreateAdditiveMaterial(_starCoreTex, 3002, out _);
            if (_trailRibbonMaterial == null)
                _trailRibbonMaterial = CreateAdditiveMaterial(_trailRibbonTex, 3001, out _);
            if (_ascentParticleMaterial == null)
                _ascentParticleMaterial = CreateAdditiveMaterial(_starCoreTex, 3002, out _);
            if (_smokeMaterial == null)
                _smokeMaterial = CreateAlphaMaterial(_smokeTex, 2998);
            if (_crateMaterial == null)
                _crateMaterial = CreateCrateMaterial(_crateTex);

            _assetsInitialized = _quadMesh != null && _starParticleMaterial != null;
        }

        private Material CreateAdditiveMaterial(Texture2D tex, int renderQueue, out bool usesTintColor)
        {
            usesTintColor = false;
            if (_additiveShader == null) return null;

            var mat = new Material(_additiveShader)
            {
                hideFlags = HideFlags.HideAndDontSave,
                mainTexture = tex != null ? (Texture)tex : Texture2D.whiteTexture,
            };

            if (mat.HasProperty(TintColorPropId))
            {
                usesTintColor = true;
                mat.SetColor(TintColorPropId, new Color(0.68f, 0.68f, 0.68f, 0.68f));
            }
            else
            {
                mat.color = Color.white;
            }

            if (string.Equals(_additiveShader.name, "Particles/Standard Unlit", StringComparison.Ordinal))
            {
                mat.SetFloat("_Mode", 1f);
                mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.One);
                mat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                mat.SetInt("_ZWrite", 0);
                mat.DisableKeyword("_ALPHABLEND_ON");
                mat.DisableKeyword("_ALPHATEST_ON");
                mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                mat.DisableKeyword("_ALPHAMODULATE_ON");
            }

            mat.renderQueue = renderQueue;
            return mat;
        }

        private Material CreateAlphaMaterial(Texture2D tex, int renderQueue)
        {
            Shader sh = _alphaShader != null ? _alphaShader : _additiveShader;
            if (sh == null) return null;

            var mat = new Material(sh)
            {
                hideFlags = HideFlags.HideAndDontSave,
                color = Color.white,
                mainTexture = tex != null ? (Texture)tex : Texture2D.whiteTexture,
            };
            mat.renderQueue = renderQueue;
            return mat;
        }

        private Material CreateCrateMaterial(Texture2D tex)
        {
            Shader sh = _crateShader != null ? _crateShader : _alphaShader;
            if (sh == null) return null;

            var mat = new Material(sh)
            {
                hideFlags = HideFlags.HideAndDontSave,
                color = Color.white,
                mainTexture = tex != null ? (Texture)tex : Texture2D.whiteTexture,
            };
            if (mat.HasProperty("_Glossiness"))
                mat.SetFloat("_Glossiness", 0.32f);
            if (mat.HasProperty("_Metallic"))
                mat.SetFloat("_Metallic", 0.18f);
            return mat;
        }

        private static Mesh CreateUnitQuadMesh()
        {
            var mesh = new Mesh
            {
                name = "NewYearFireworkQuad",
                hideFlags = HideFlags.HideAndDontSave,
            };
            mesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3(0.5f, -0.5f, 0f),
                new Vector3(0.5f, 0.5f, 0f),
                new Vector3(-0.5f, 0.5f, 0f),
            };
            mesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f),
            };
            mesh.colors = new[]
            {
                Color.white,
                Color.white,
                Color.white,
                Color.white,
            };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            mesh.RecalculateNormals();
            mesh.bounds = new Bounds(Vector3.zero, new Vector3(4f, 4f, 4f));
            return mesh;
        }

        private static Mesh CreateMortarCrateMesh()
        {
            var verts = new List<Vector3>();
            var uvs = new List<Vector2>();
            var colors = new List<Color>();
            var tris = new List<int>();

            // UV quadrants in CreateMortarCrateTexture (with 0.02 inset padding):
            // Bottom-left: crimson wood planks + gold border + 4-point star crest
            Rect woodUv = new Rect(0.02f, 0.02f, 0.46f, 0.46f);
            // Top-left: brushed gold trim / mortar collar
            Rect goldUv = new Rect(0.03f, 0.53f, 0.44f, 0.44f);
            // Bottom-right left half: dark gunmetal steel tubes
            Rect steelUv = new Rect(0.53f, 0.03f, 0.19f, 0.44f);
            // Bottom-right right half: deep matte charcoal bore
            Rect boreUv = new Rect(0.78f, 0.04f, 0.18f, 0.42f);
            // Top-right: braided hemp fuse cord with glowing ember cap
            Rect fuseUv = new Rect(0.53f, 0.53f, 0.44f, 0.44f);

            // Main red-lacquered wooden box (0.46 x 0.24 x 0.46 m) resting on y = 0
            AddBox(verts, uvs, colors, tris, new Vector3(0f, 0.12f, 0f), new Vector3(0.46f, 0.24f, 0.46f), Color.white, woodUv);

            // Top golden trim collar framing the mortar tubes
            AddBox(verts, uvs, colors, tris, new Vector3(0f, 0.235f, 0f), new Vector3(0.49f, 0.04f, 0.49f), Color.white, goldUv);

            // 9 angled mortar tubes arranged in a 3x3 rack with gunmetal barrels + gleaming brass collars
            for (int row = -1; row <= 1; row++)
            {
                for (int col = -1; col <= 1; col++)
                {
                    Vector3 basePos = new Vector3(col * 0.115f, 0.22f, row * 0.115f);
                    Quaternion tilt = Quaternion.Euler(-row * 5.0f, 0f, -col * 12.0f);
                    AddCylinderTube(
                        verts, uvs, colors, tris,
                        basePos,
                        tilt,
                        radius: 0.036f,
                        height: 0.135f,
                        sides: 8,
                        bodyUv: steelUv,
                        rimUv: goldUv,
                        boreUv: boreUv);
                }
            }

            // Center braided fuse igniter post
            AddCylinderTube(
                verts, uvs, colors, tris,
                new Vector3(0f, 0.24f, 0f),
                Quaternion.identity,
                radius: 0.011f,
                height: 0.14f,
                sides: 6,
                bodyUv: fuseUv,
                rimUv: fuseUv,
                boreUv: fuseUv);

            var mesh = new Mesh
            {
                name = "NewYearMortarBatteryCrate",
                hideFlags = HideFlags.HideAndDontSave,
            };
            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetColors(colors);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void AddBox(
            List<Vector3> verts,
            List<Vector2> uvs,
            List<Color> colors,
            List<int> tris,
            Vector3 center,
            Vector3 size,
            Color color,
            Rect uvRect)
        {
            Vector3 h = size * 0.5f;
            Vector3 p000 = center + new Vector3(-h.x, -h.y, -h.z);
            Vector3 p100 = center + new Vector3(h.x, -h.y, -h.z);
            Vector3 p110 = center + new Vector3(h.x, h.y, -h.z);
            Vector3 p010 = center + new Vector3(-h.x, h.y, -h.z);
            Vector3 p001 = center + new Vector3(-h.x, -h.y, h.z);
            Vector3 p101 = center + new Vector3(h.x, -h.y, h.z);
            Vector3 p111 = center + new Vector3(h.x, h.y, h.z);
            Vector3 p011 = center + new Vector3(-h.x, h.y, h.z);

            AddQuadUvRect(verts, uvs, colors, tris, p000, p010, p110, p100, color, uvRect); // Front -Z
            AddQuadUvRect(verts, uvs, colors, tris, p101, p111, p011, p001, color, uvRect); // Back +Z
            AddQuadUvRect(verts, uvs, colors, tris, p001, p011, p010, p000, color, uvRect); // Left -X
            AddQuadUvRect(verts, uvs, colors, tris, p100, p110, p111, p101, color, uvRect); // Right +X
            AddQuadUvRect(verts, uvs, colors, tris, p010, p011, p111, p110, color, uvRect); // Top +Y
            AddQuadUvRect(verts, uvs, colors, tris, p001, p000, p100, p101, color, uvRect); // Bottom -Y
        }

        private static void AddCylinderTube(
            List<Vector3> verts,
            List<Vector2> uvs,
            List<Color> colors,
            List<int> tris,
            Vector3 basePos,
            Quaternion tilt,
            float radius,
            float height,
            int sides,
            Rect bodyUv,
            Rect rimUv,
            Rect boreUv)
        {
            float collarY = height * 0.84f;
            for (int i = 0; i < sides; i++)
            {
                float a0 = (i / (float)sides) * Mathf.PI * 2f;
                float a1 = ((i + 1) / (float)sides) * Mathf.PI * 2f;

                float cos0 = Mathf.Cos(a0) * radius;
                float sin0 = Mathf.Sin(a0) * radius;
                float cos1 = Mathf.Cos(a1) * radius;
                float sin1 = Mathf.Sin(a1) * radius;

                Vector3 b0 = basePos + tilt * new Vector3(cos0, 0f, sin0);
                Vector3 b1 = basePos + tilt * new Vector3(cos1, 0f, sin1);
                Vector3 m0 = basePos + tilt * new Vector3(cos0, collarY, sin0);
                Vector3 m1 = basePos + tilt * new Vector3(cos1, collarY, sin1);
                Vector3 t0 = basePos + tilt * new Vector3(cos0, height, sin0);
                Vector3 t1 = basePos + tilt * new Vector3(cos1, height, sin1);

                AddQuadUvRect(verts, uvs, colors, tris, b1, m1, m0, b0, Color.white, bodyUv);
                AddQuadUvRect(verts, uvs, colors, tris, m1, t1, t0, m0, Color.white, rimUv);

                // Recessed dark bore cap (clockwise viewed from +Y, single UV rect prevents bleed)
                Vector3 centerTop = basePos + tilt * new Vector3(0f, height * 0.92f, 0f);
                int idx = verts.Count;
                verts.Add(t1);
                verts.Add(centerTop);
                verts.Add(t0);
                uvs.Add(new Vector2(boreUv.xMin, boreUv.yMin));
                uvs.Add(new Vector2(boreUv.xMin + boreUv.width * 0.5f, boreUv.yMax));
                uvs.Add(new Vector2(boreUv.xMax, boreUv.yMin));
                colors.Add(Color.white);
                colors.Add(Color.white);
                colors.Add(Color.white);
                tris.Add(idx);
                tris.Add(idx + 1);
                tris.Add(idx + 2);
            }
        }

        private static void AddQuadUvRect(
            List<Vector3> verts,
            List<Vector2> uvs,
            List<Color> colors,
            List<int> tris,
            Vector3 v0,
            Vector3 v1,
            Vector3 v2,
            Vector3 v3,
            Color color,
            Rect uvRect)
        {
            int idx = verts.Count;
            verts.Add(v0);
            verts.Add(v1);
            verts.Add(v2);
            verts.Add(v3);

            uvs.Add(new Vector2(uvRect.xMin, uvRect.yMin));
            uvs.Add(new Vector2(uvRect.xMin, uvRect.yMax));
            uvs.Add(new Vector2(uvRect.xMax, uvRect.yMax));
            uvs.Add(new Vector2(uvRect.xMax, uvRect.yMin));

            colors.Add(color);
            colors.Add(color);
            colors.Add(color);
            colors.Add(color);

            tris.Add(idx + 0);
            tris.Add(idx + 1);
            tris.Add(idx + 2);
            tris.Add(idx + 0);
            tris.Add(idx + 2);
            tris.Add(idx + 3);
        }

        private static Texture2D CreateStarCoreTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };

            float half = (size - 1) * 0.5f;
            Color[] pixels = new Color[size * size];

            for (int y = 0; y < size; y++)
            {
                float dy = (y - half) / half;
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float radial = Mathf.Pow(Mathf.Clamp01(1f - r), 2.5f);
                    float hotCenter = Mathf.Exp(-r * r * 14.0f);
                    float crossSpike = (Mathf.Exp(-Mathf.Abs(dx) * 9.0f) * Mathf.Exp(-Mathf.Abs(dy) * 2.2f) +
                                        Mathf.Exp(-Mathf.Abs(dy) * 9.0f) * Mathf.Exp(-Mathf.Abs(dx) * 2.2f)) * 0.36f * Mathf.Clamp01(1f - r);

                    float alpha = Mathf.Clamp01(radial + hotCenter * 0.65f + crossSpike);
                    pixels[y * size + x] = new Color(1f, 1f, 1f, alpha);
                }
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D CreateRadialGlowTexture(int size, float sharpness)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };

            float half = (size - 1) * 0.5f;
            Color[] pixels = new Color[size * size];

            for (int y = 0; y < size; y++)
            {
                float dy = (y - half) / half;
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float alpha = Mathf.Pow(Mathf.Clamp01(1f - r), sharpness);
                    pixels[y * size + x] = new Color(1f, 1f, 1f, alpha);
                }
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D CreateTrailRibbonTexture(int width, int height)
        {
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };

            float halfY = (height - 1) * 0.5f;
            Color[] pixels = new Color[width * height];

            for (int y = 0; y < height; y++)
            {
                float dy = (y - halfY) / halfY;
                float crossFalloff = Mathf.Exp(-dy * dy * 4.2f) * Mathf.Clamp01(1f - Mathf.Abs(dy));
                for (int x = 0; x < width; x++)
                {
                    float u = x / (float)(width - 1);
                    float cap = Mathf.Min(1f, u * 4.0f) * Mathf.Min(1f, (1f - u) * 8.0f);
                    float alpha = Mathf.Clamp01(crossFalloff * (0.65f + 0.35f * cap));
                    pixels[y * width + x] = new Color(1f, 1f, 1f, alpha);
                }
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D CreateMortarCrateTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };

            Color[] pixels = new Color[size * size];
            Color crimsonWood = new Color(0.62f, 0.10f, 0.12f, 1f);
            Color darkTrim = new Color(0.24f, 0.05f, 0.06f, 1f);
            Color goldBand = new Color(0.95f, 0.76f, 0.24f, 1f);
            Color starGold = new Color(1.00f, 0.90f, 0.50f, 1f);
            Color gunmetal = new Color(0.22f, 0.24f, 0.28f, 1f);
            Color boreCharcoal = new Color(0.05f, 0.04f, 0.04f, 1f);
            Color hempCord = new Color(0.78f, 0.68f, 0.48f, 1f);
            Color emberTip = new Color(1.00f, 0.45f, 0.14f, 1f);

            int half = size / 2;
            int quarter = size / 4;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    Color c;
                    if (x < half && y < half)
                    {
                        // Bottom-left quadrant: crimson wood planks + dark border + gold trim + 4-point star
                        bool border = x < 8 || x >= half - 8 || y < 8 || y >= half - 8;
                        bool innerGold = !border && (x < 13 || x >= half - 13 || y < 13 || y >= half - 13);
                        bool plankLine = (y % 24 == 0);

                        c = crimsonWood;
                        if (border) c = darkTrim;
                        else if (innerGold) c = goldBand;
                        else if (plankLine) c = Color.Lerp(crimsonWood, darkTrim, 0.55f);

                        int dx = Math.Abs(x - quarter);
                        int dy = Math.Abs(y - quarter);
                        if ((dx < 3 && dy < 24) || (dy < 3 && dx < 24) || (Math.Abs(dx - dy) < 2 && dx < 16))
                            c = starGold;
                    }
                    else if (x < half && y >= half)
                    {
                        // Top-left quadrant: brushed gleaming brass/gold metal
                        float sheen = 0.88f + 0.12f * Mathf.Sin(x * 0.35f);
                        c = new Color(goldBand.r * sheen, goldBand.g * sheen, goldBand.b * sheen, 1f);
                    }
                    else if (x >= half && y < half)
                    {
                        // Bottom-right quadrant: left half gunmetal steel, right half deep charcoal bore
                        int boreStart = half + quarter;
                        if (x >= boreStart)
                        {
                            c = boreCharcoal;
                        }
                        else
                        {
                            float sheen = 0.86f + 0.14f * Mathf.Sin((x - half) * 0.45f);
                            c = new Color(gunmetal.r * sheen, gunmetal.g * sheen, gunmetal.b * sheen, 1f);
                        }
                    }
                    else
                    {
                        // Top-right quadrant: braided fuse cord + glowing ember top band
                        if (y > size - 24)
                            c = emberTip;
                        else
                        {
                            float twist = 0.85f + 0.15f * Mathf.Sin((x + y) * 0.55f);
                            c = new Color(hempCord.r * twist, hempCord.g * twist, hempCord.b * twist, 1f);
                        }
                    }

                    pixels[y * size + x] = c;
                }
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static void DestroyAsset<T>(ref T obj) where T : UnityEngine.Object
        {
            if (obj != null)
            {
                UnityEngine.Object.Destroy(obj);
                obj = null;
            }
        }
    }
}
