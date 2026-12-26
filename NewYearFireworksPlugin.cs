using System;
using BepInEx;
using BepInEx.Configuration;
using SailwindCoop.ModBridge;
using SailwindNewYearFireworks.Core;
using SailwindNewYearFireworks.Visuals;
using UnityEngine;

namespace SailwindNewYearFireworks
{
    /// <summary>
    /// Standalone New Year Fireworks plugin for Sailwind with zero-dependency SailwindCoop.ModApi v2
    /// multiplayer sync (cross-bubble rockets, boat-tracked 3D mortar battery shows, Floating Origin safety,
    /// and late-joiner reconstruction).
    /// </summary>
    [BepInPlugin(ModGuid, ModName, ModVersion)]
    [BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class NewYearFireworksPlugin : BaseUnityPlugin
    {
        public const string ModGuid = "com.pander33.sailwind.newyearfireworks";
        public const string ModName = "New Year Fireworks";
        public const string ModVersion = "1.0.2";

        private const string KeybindIdFireRocket = "fire_rocket";
        private const string KeybindIdFireShow = "fire_show";
        private const string KeybindIdCycleStyle = "cycle_style";

        private ConfigEntry<KeyCode> _cfgFireRocketKey;
        private ConfigEntry<KeyCode> _cfgCycleStyleKey;
        private ConfigEntry<KeyCode> _cfgFireShowKey;
        private ConfigEntry<FireworkSelection> _cfgDefaultStyle;
        private ConfigEntry<float> _cfgRocketCooldownSeconds;
        private ConfigEntry<float> _cfgShowCooldownSeconds;
        private ConfigEntry<int> _cfgShowRocketCount;
        private ConfigEntry<float> _cfgShowIntervalSeconds;
        private ConfigEntry<float> _cfgLightIntensityMultiplier;
        private ConfigEntry<float> _cfgParticleScale;
        private ConfigEntry<float> _cfgFireworkVolume;
        private ConfigEntry<bool> _cfgSpeedOfSoundDelay;
        private ConfigEntry<FireworkAudioMode> _cfgAudioPack;

        private CoopModBridge _coop;
        private FireworkVisualController _visuals;
        private NewYearFireworksRunner _runner;
        private readonly FireworkDeduplicator _rocketDedup = new FireworkDeduplicator(256);
        private readonly FireworkDeduplicator _showDedup = new FireworkDeduplicator(64);
        private readonly FireworkInboundRateLimiter _inboundRateLimiter = new FireworkInboundRateLimiter();
        private readonly FireworkPendingQueue _pendingQueue = new FireworkPendingQueue();
        private readonly System.Random _uidRng = new System.Random(Guid.NewGuid().GetHashCode());
        private FireworkSessionState _sessionState;

        private float _nextRocketAllowedAt;
        private float _nextShowAllowedAt;
        private uint _localSeq;
        private bool _destroyed;
        private bool _wasInSession;
        private bool _writingDefaultStyleConfig;
        private bool _writingKeybindConfig;

        private string _toastText = "";
        private FireworkSelection _toastSelection;
        private float _toastUntil;
        private Texture2D _toastBgTex;
        private GUIStyle _toastBoxStyle;
        private GUIStyle _toastLabelStyle;

        private Action<byte, uint, Guid, bool, bool> _onSessionStartedHandler;
        private Action<string> _onSessionEndedHandler;
        private Action<byte, ushort, ushort, Guid, uint, Guid, string, uint, bool, bool, bool, byte[]> _onStateChangedHandler;

        private void Awake()
        {
            _cfgFireRocketKey = Config.Bind("Controls", "FireRocketKey", KeyCode.U,
                "Key to launch a single New Year firework rocket into the sky.");
            _cfgCycleStyleKey = Config.Bind("Controls", "CycleStyleKey", KeyCode.Y,
                "Key to cycle the firework shell style (Shift + FireRocketKey also cycles).");
            _cfgFireShowKey = Config.Bind("Controls", "FireShowKey", KeyCode.J,
                "Key to place a 3D Festive Mortar Battery on deck/shore and fire a full show (Ctrl + FireRocketKey also works).");

            _cfgDefaultStyle = Config.Bind("General", "DefaultStyle", FireworkSelection.FestiveMix,
                "Default firework shell style when starting a session.");
            _cfgRocketCooldownSeconds = Config.Bind("General", "RocketCooldownSeconds", 0.80f,
                new ConfigDescription("Minimum delay in seconds between single rocket launches.", new AcceptableValueRange<float>(0.25f, 15.0f)));
            _cfgShowCooldownSeconds = Config.Bind("General", "ShowCooldownSeconds", 4.0f,
                new ConfigDescription("Minimum delay in seconds between placing mortar battery shows.", new AcceptableValueRange<float>(1.0f, 30.0f)));
            _cfgShowRocketCount = Config.Bind("General", "ShowRocketCount", (int)FireworkShowChoreographer.DefaultRocketCount,
                new ConfigDescription("Number of shells fired by each mortar battery show.", new AcceptableValueRange<int>(FireworkProtocol.MinShowRockets, FireworkProtocol.MaxShowRockets)));
            _cfgShowIntervalSeconds = Config.Bind("General", "ShowIntervalSeconds", FireworkShowChoreographer.DefaultIntervalSeconds,
                new ConfigDescription("Base seconds between mortar launches before the rapid finale salvo.", new AcceptableValueRange<float>(FireworkProtocol.MinShowIntervalSec, FireworkProtocol.MaxShowIntervalSec)));

            _cfgLightIntensityMultiplier = Config.Bind("Visuals", "LightIntensityMultiplier", 1.15f,
                new ConfigDescription("Scale factor for burst lighting on sails, decks, and ocean waves.", new AcceptableValueRange<float>(0.1f, 3.0f)));
            _cfgParticleScale = Config.Bind("Visuals", "ParticleScale", 1.05f,
                new ConfigDescription("Scale factor for burst stars and ribbon trail widths.", new AcceptableValueRange<float>(0.5f, 2.0f)));

            _cfgFireworkVolume = Config.Bind("Audio", "FireworkVolume", 0.90f,
                new ConfigDescription("Volume for firework mortar thumps, whistles, sky booms, and crackles.", new AcceptableValueRange<float>(0f, 1.0f)));
            _cfgSpeedOfSoundDelay = Config.Bind("Audio", "SpeedOfSoundDelay", true,
                "Delay sky explosion audio realistically by distance at 343 m/s.");
            _cfgAudioPack = Config.Bind("Audio", "AudioPack", FireworkAudioMode.RealHybrid,
                "Audio pack: RealHybrid (embedded CC0 real firework recordings with A/B variations) or Procedural (synthesized).");

            _sessionState = new FireworkSessionState(_cfgDefaultStyle.Value);
            _cfgDefaultStyle.SettingChanged += OnDefaultStyleConfigChanged;
            _cfgAudioPack.SettingChanged += OnAudioPackConfigChanged;
            _cfgFireRocketKey.SettingChanged += OnKeybindConfigChanged;
            _cfgFireShowKey.SettingChanged += OnKeybindConfigChanged;
            _cfgCycleStyleKey.SettingChanged += OnKeybindConfigChanged;

            _coop = new CoopModBridge(
                modGuid: ModGuid,
                displayName: ModName,
                modVersion: ModVersion,
                schemaVersion: FireworkProtocol.SchemaVersion,
                requirementPolicy: CoopModBridge.PolicyClientOptional);

            RegisterCoopMenuKeybinds();

            _visuals = new FireworkVisualController(_coop, Logger);
            FireworkAudio.SetAudioMode(_cfgAudioPack.Value, Logger);

            var runnerGo = new GameObject("SailwindNewYearFireworks_Runner");
            DontDestroyOnLoad(runnerGo);
            runnerGo.hideFlags = HideFlags.HideAndDontSave;
            _runner = runnerGo.AddComponent<NewYearFireworksRunner>();
            _runner.Owner = this;

            _onSessionStartedHandler = OnSessionStarted;
            _onSessionEndedHandler = OnSessionEnded;
            _onStateChangedHandler = OnStateChanged;

            _coop.SessionStarted += _onSessionStartedHandler;
            _coop.SessionEnded += _onSessionEndedHandler;
            _coop.StateChanged += _onStateChangedHandler;
            _coop.RegisterPacketHandler(FireworkProtocol.MsgFireworkLaunched, reliable: true, OnRocketPacketReceived);
            _coop.RegisterPacketHandler(FireworkProtocol.MsgFireworkShowStarted, reliable: true, OnShowPacketReceived);

            Logger.LogInfo("[NewYearFireworks] Initialized v" + ModVersion +
                " (SailwindCoop loaded=" + CoopModBridge.IsCoopLoaded +
                ", BridgeApi=" + CoopModBridge.BridgeApiVersion + ")");
        }

        private void OnSessionStarted(byte topology, uint localNetId, Guid localPlayerId, bool isBubbleLeader, bool isWorldAuthority)
        {
            if (_destroyed) return;
            _coop.RunGuarded(() =>
            {
                _rocketDedup.Clear();
                _showDedup.Clear();
                _inboundRateLimiter.Clear();
                _pendingQueue.Clear();
                _nextRocketAllowedAt = 0f;
                _nextShowAllowedAt = 0f;
                if (_visuals != null)
                    _visuals.ClearAll();

                bool hasServerStyle = false;
                FireworkSelection serverStyle = FireworkSelection.FestiveMix;
                if (localPlayerId != Guid.Empty &&
                    _coop.TryGetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, out byte[] rawStyle, out _, playerId: localPlayerId))
                {
                    hasServerStyle = FireworkProtocol.TryDecodePreferredStyle(rawStyle, out serverStyle);
                }

                _sessionState.BeginSession(localPlayerId, hasServerStyle, serverStyle);

                if (localPlayerId != Guid.Empty &&
                    _coop.TryGetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyLastActiveEvent, out byte[] active, out uint rev, playerId: localPlayerId))
                    ReceiveBaseline(localPlayerId, rev, active);
            });
        }

        private void OnSessionEnded(string reason)
        {
            if (_destroyed) return;
            _ownBaseline = default;
            _lastRetiredRevision = _ownBaselineRevision = 0;
            _sessionState.EndSession();
            _rocketDedup.Clear();
            _showDedup.Clear();
            _inboundRateLimiter.Clear();
            _pendingQueue.Clear();
            _nextRocketAllowedAt = 0f;
            _nextShowAllowedAt = 0f;
            if (_visuals != null)
                _visuals.ClearAll();
        }

        private static EffectRunStamp Clock() => CoopModBridge.TryGetNetworkRunTimeMs(out Guid run, out long ms)
            ? new EffectRunStamp(run, ms) : default;

        private EffectRunStamp _ownBaseline;
        private uint _ownBaselineRevision;
        private float _ownBaselineReceivedAt;
        private uint _lastRetiredRevision;

        private void RetireOwn(Guid owner, uint revision)
        {
            if (owner == Guid.Empty || owner != _sessionState.LocalPlayerId || revision == 0 ||
                revision <= _lastRetiredRevision) return;
            _lastRetiredRevision = revision;
            // Do not unconditionally delete the slot: a newer launch may have arrived in the meantime.
            _coop.SubmitSingleCas(CoopModBridge.ScopePlayer, FireworkProtocol.KeyLastActiveEvent, null,
                revision, playerId: owner);
        }
        private float _ownBaselineDuration;
        private bool _ownBaselineIsShow;

        private void ReceiveBaseline(Guid playerId, uint revision, byte[] value)
        {
            if (!FireworkProtocol.TryDecodeBaseline(value, out var stamp, out var kind, out var launch, out var show))
            {
                // Older raw events and damaged values of our format are expendable. Unknown future
                // formats may still be meaningful to another version; never erase them.
                if (value != null && value.Length != 0 && (value[0] == EffectRunStamp.Format ||
                    FireworkProtocol.TryDecodeActiveEvent(value, out _, out _, out _)))
                    RetireOwn(playerId, revision);
                return;
            }
            bool isShow = kind == FireworkActiveEventKind.Show;
            if (isShow) _pendingQueue.EnqueueShow(show, true, Time.unscaledTime, _showDedup, stamp);
            else _pendingQueue.EnqueueRocket(launch, true, Time.unscaledTime, _rocketDedup, stamp);
            if (playerId != Guid.Empty && playerId == _sessionState.LocalPlayerId &&
                revision > _ownBaselineRevision && revision > _lastRetiredRevision)
            {
                _ownBaselineReceivedAt = Time.unscaledTime;
                _ownBaseline = stamp;
                _ownBaselineRevision = revision;
                _ownBaselineIsShow = isShow;
                _ownBaselineDuration = isShow ? FireworkShowChoreographer.ComputeTotalShowDuration(show)
                    : FireworkPalette.TotalDurationSeconds(launch.Style);
                CheckOwnBaseline();
            }
        }

        private void CheckOwnBaseline()
        {
            if (!_ownBaseline.IsValid) return;
            // A baseline's full lifetime has elapsed if no run sample was available for that long
            // after receipt. Resolve that observed revision once; a newer launch is safe via CAS.
            if (!_ownBaseline.TryResolveOwnBaseline(Clock(), _ownBaselineReceivedAt, Time.unscaledTime,
                _ownBaselineDuration + FireworkSessionState.EventTtlPaddingSeconds, out double age)) return;
            _ownBaseline = default;
            if (age < 0 || age >= _ownBaselineDuration)
            {
                RetireOwn(_sessionState.LocalPlayerId, _ownBaselineRevision);
                return;
            }
            _sessionState.OnLocalBaselineActiveEvent(age, _ownBaselineDuration, _ownBaselineIsShow, Time.unscaledTime, _ownBaselineRevision);
        }

        private void OnStateChanged(
            byte scope,
            ushort keyId,
            ushort boatIndex,
            Guid vesselId,
            uint itemId,
            Guid playerId,
            string sceneKey,
            uint revision,
            bool deleted,
            bool fromServerPlugin,
            bool isBaseline,
            byte[] value)
        {
            if (_destroyed || deleted || scope != CoopModBridge.ScopePlayer)
                return;
            if (keyId != FireworkProtocol.KeyPreferredStyle && keyId != FireworkProtocol.KeyLastActiveEvent)
                return;

            _coop.RunGuarded(() =>
            {
                if (keyId == FireworkProtocol.KeyPreferredStyle)
                {
                    if (FireworkProtocol.TryDecodePreferredStyle(value, out FireworkSelection savedStyle))
                        _sessionState.OnRemotePreferredStyle(playerId, savedStyle, isBaseline, fromServerPlugin);
                    return;
                }

                if (keyId == FireworkProtocol.KeyLastActiveEvent)
                {
                    _sessionState.ObserveActivePublication(playerId, revision, value);
                    if (isBaseline) ReceiveBaseline(playerId, revision, value);
                }
            });
        }

        private void OnRocketPacketReceived(uint senderNetId, ushort msgId, bool reliable, byte[] payload)
        {
            if (_destroyed || payload == null || payload.Length != FireworkProtocol.LaunchPayloadBytes)
                return;

            _coop.RunGuarded(() =>
            {
                if (!FireworkProtocol.TryDecodeLaunch(payload, out FireworkLaunchData launch))
                    return;

                FireworkLaunchData safeLaunch = FireworkProtocol.SanitizeLaunch(launch);
                if (_rocketDedup.Contains(safeLaunch.RocketUid))
                    return;
                if (!_inboundRateLimiter.AllowRocket(senderNetId, Time.unscaledTime))
                    return;

                if (IsWorldSettledForSpawn() && _visuals != null && _visuals.SpawnRocket(
                        safeLaunch,
                        initialAgeSeconds: 0f,
                        playSounds: true,
                        audioVolume: _cfgFireworkVolume.Value,
                        lightIntensityMultiplier: _cfgLightIntensityMultiplier.Value,
                        speedOfSoundDelay: _cfgSpeedOfSoundDelay.Value,
                        particleScale: _cfgParticleScale.Value))
                {
                    _rocketDedup.TryMarkSeen(safeLaunch.RocketUid);
                }
                else
                {
                    _pendingQueue.EnqueueRocket(safeLaunch, isBaseline: false, nowRealtimeSec: Time.unscaledTime, dedup: _rocketDedup);
                }
            });
        }

        private void OnShowPacketReceived(uint senderNetId, ushort msgId, bool reliable, byte[] payload)
        {
            if (_destroyed || payload == null || payload.Length != FireworkProtocol.ShowPayloadBytes)
                return;

            _coop.RunGuarded(() =>
            {
                if (!FireworkProtocol.TryDecodeShow(payload, out FireworkShowData show))
                    return;

                FireworkShowData safeShow = FireworkProtocol.SanitizeShow(show);
                if (_showDedup.Contains(safeShow.ShowUid))
                    return;
                if (!_inboundRateLimiter.AllowShow(senderNetId, Time.unscaledTime))
                    return;

                if (IsWorldSettledForSpawn() && _visuals != null && _visuals.SpawnShow(
                        safeShow,
                        initialAgeSeconds: 0f,
                        playAudio: true,
                        audioVolume: _cfgFireworkVolume.Value,
                        lightIntensityMultiplier: _cfgLightIntensityMultiplier.Value,
                        speedOfSoundDelay: _cfgSpeedOfSoundDelay.Value,
                        particleScale: _cfgParticleScale.Value))
                {
                    _showDedup.TryMarkSeen(safeShow.ShowUid);
                }
                else
                {
                    _pendingQueue.EnqueueShow(safeShow, isBaseline: false, nowRealtimeSec: Time.unscaledTime, dedup: _showDedup);
                }
            });
        }

        internal void OnRunnerUpdate()
        {
            if (_destroyed || _visuals == null) return;

            bool inSession = CoopModBridge.IsInSession;
            if (_wasInSession && !inSession)
            {
                _ownBaseline = default;
                _lastRetiredRevision = _ownBaselineRevision = 0;
                _sessionState.EndSession();
                _rocketDedup.Clear();
                _showDedup.Clear();
                _inboundRateLimiter.Clear();
                _pendingQueue.Clear();
                _nextRocketAllowedAt = 0f;
                _nextShowAllowedAt = 0f;
                if (_visuals != null)
                    _visuals.ClearAll();
            }
            _wasInSession = inSession;

            CheckOwnBaseline();
            FlushPendingMaintenance(forceFlushStyle: false, inSession: inSession);

            if (!GameState.playing)
            {
                if (_visuals.ActiveRocketCount > 0 || _visuals.ActiveShowCount > 0)
                    _visuals.ClearAll();

                _pendingQueue.DrainReady(
                    worldReady: false,
                    clock: _pendingQueue.Count == 0 ? default : Clock(),
                    nowRealtimeSec: Time.unscaledTime,
                    observerRealPos: default(FireworkVec3),
                    horizonMeters: FireworkVisualController.ObserverHorizonCullMeters,
                    rocketDedup: _rocketDedup,
                    showDedup: _showDedup,
                    spawnRocketAction: null,
                    spawnShowAction: null);
                return;
            }

            if (GameState.currentlyLoading)
            {
                _visuals.PauseActiveAudio();
                _pendingQueue.DrainReady(
                    worldReady: false,
                    clock: _pendingQueue.Count == 0 ? default : Clock(),
                    nowRealtimeSec: Time.unscaledTime,
                    observerRealPos: default(FireworkVec3),
                    horizonMeters: FireworkVisualController.ObserverHorizonCullMeters,
                    rocketDedup: _rocketDedup,
                    showDedup: _showDedup,
                    spawnRocketAction: null,
                    spawnShowAction: null);
                return;
            }

            _visuals.Tick(
                Time.deltaTime,
                _cfgFireworkVolume.Value,
                _cfgLightIntensityMultiplier.Value,
                _cfgSpeedOfSoundDelay.Value,
                _cfgParticleScale.Value);

            DrainPendingEvents();

            if (!IsGameplayInputAllowed())
                return;

            bool cyclePressed = _cfgCycleStyleKey.Value != KeyCode.None && Input.GetKeyDown(_cfgCycleStyleKey.Value);
            bool fireRocketPressed = _cfgFireRocketKey.Value != KeyCode.None && Input.GetKeyDown(_cfgFireRocketKey.Value);
            bool fireShowPressed = _cfgFireShowKey.Value != KeyCode.None && Input.GetKeyDown(_cfgFireShowKey.Value);
            bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool ctrlHeld = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);

            if (cyclePressed || (fireRocketPressed && shiftHeld))
            {
                CycleSelectedStyle(inSession);
                return;
            }

            if (fireShowPressed || (fireRocketPressed && ctrlHeld))
            {
                TryStartLocalShow();
                return;
            }

            if (fireRocketPressed && !shiftHeld && !ctrlHeld)
                TryFireLocalRocket();
        }

        internal void OnRunnerLateUpdate()
        {
            if (_destroyed || _visuals == null || !GameState.playing || GameState.currentlyLoading)
                return;

            _visuals.LateTick();
        }

        private bool IsWorldSettledForSpawn()
        {
            Transform body = FireworkCoords.ResolveLocalPlayerBody(_coop);
            return GameState.playing &&
                   !GameState.currentlyLoading &&
                   !GameState.justStarted &&
                   FireworkCoords.IsOriginReady &&
                   !FireworkCoords.IsOriginShifting &&
                   body != null;
        }

        private void DrainPendingEvents()
        {
            if (_pendingQueue.Count == 0 || _visuals == null)
                return;

            Transform playerBody = FireworkCoords.ResolveLocalPlayerBody(_coop);
            bool worldSettled = GameState.playing &&
                                !GameState.currentlyLoading &&
                                !GameState.justStarted &&
                                FireworkCoords.IsOriginReady &&
                                !FireworkCoords.IsOriginShifting &&
                                playerBody != null;

            FireworkVec3 observerReal = default(FireworkVec3);
            if (worldSettled)
            {
                Camera cam = FireworkCoords.ResolveActiveCamera(_coop);
                Vector3 observerLocal = cam != null ? cam.transform.position : playerBody.position;
                observerReal = FireworkCoords.FromUnity(FireworkCoords.ToReal(observerLocal));
            }

            _pendingQueue.DrainReady(
                worldReady: worldSettled,
                clock: _pendingQueue.Count == 0 ? default : Clock(),
                nowRealtimeSec: Time.unscaledTime,
                observerRealPos: observerReal,
                horizonMeters: FireworkVisualController.ObserverHorizonCullMeters,
                rocketDedup: _rocketDedup,
                showDedup: _showDedup,
                spawnRocketAction: SpawnRocketFromPending,
                spawnShowAction: SpawnShowFromPending);
        }

        private bool SpawnRocketFromPending(FireworkLaunchData launch, float ageSeconds, bool playSounds)
        {
            if (_visuals == null) return false;
            return _visuals.SpawnRocket(
                launch,
                ageSeconds,
                playSounds: playSounds,
                audioVolume: _cfgFireworkVolume.Value,
                lightIntensityMultiplier: _cfgLightIntensityMultiplier.Value,
                speedOfSoundDelay: _cfgSpeedOfSoundDelay.Value,
                particleScale: _cfgParticleScale.Value);
        }

        private bool SpawnShowFromPending(FireworkShowData show, float ageSeconds, bool playAudio)
        {
            if (_visuals == null) return false;
            return _visuals.SpawnShow(
                show,
                ageSeconds,
                playAudio: playAudio,
                audioVolume: _cfgFireworkVolume.Value,
                lightIntensityMultiplier: _cfgLightIntensityMultiplier.Value,
                speedOfSoundDelay: _cfgSpeedOfSoundDelay.Value,
                particleScale: _cfgParticleScale.Value);
        }

        // The committed cache can already contain our echo when SetState completed synchronously.
        // Match its exact payload; observing any other revision is not sufficient.
        private void ObserveCachedPublication()
        {
            Guid owner = _sessionState.LocalPlayerId;
            if (owner != Guid.Empty && _coop.TryGetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyLastActiveEvent,
                out byte[] value, out uint rev, playerId: owner))
                _sessionState.ObserveActivePublication(owner, rev, value);
        }

        private void FlushPendingMaintenance(bool forceFlushStyle, bool inSession)
        {
            _sessionState.PollMaintenance(
                Time.unscaledTime,
                inSession: inSession,
                forceFlushStyle: forceFlushStyle,
                out bool flushNetworkStyle,
                out bool flushConfigSave,
                out bool clearPublishedEvent,
                out byte[] publishDeferredEvent);

            if (flushNetworkStyle && _sessionState.LocalPlayerId != Guid.Empty)
            {
                _coop.SetState(
                    scope: CoopModBridge.ScopePlayer,
                    keyId: FireworkProtocol.KeyPreferredStyle,
                    value: FireworkProtocol.EncodePreferredStyle(_sessionState.SelectedStyle),
                    playerId: _sessionState.LocalPlayerId,
                    visibility: CoopModBridge.VisibilityOwnerOnly);
            }

            if (flushConfigSave)
            {
                _writingDefaultStyleConfig = true;
                try
                {
                    _cfgDefaultStyle.Value = _sessionState.SelectedStyle;
                    if (!Config.SaveOnConfigSet)
                        Config.Save();
                }
                finally
                {
                    _writingDefaultStyleConfig = false;
                }
            }

            if (publishDeferredEvent != null && _sessionState.LocalPlayerId != Guid.Empty)
            {
                _coop.SetState(
                    scope: CoopModBridge.ScopePlayer,
                    keyId: FireworkProtocol.KeyLastActiveEvent,
                    value: publishDeferredEvent,
                    playerId: _sessionState.LocalPlayerId,
                    visibility: CoopModBridge.VisibilityPublic);
                ObserveCachedPublication();
            }

            if (clearPublishedEvent)
                RetireOwn(_sessionState.LocalPlayerId, _sessionState.TakeCleanupRevision());
        }

        private void OnDefaultStyleConfigChanged(object sender, EventArgs e)
        {
            if (_destroyed || _writingDefaultStyleConfig || _sessionState == null)
                return;

            _sessionState.OnExternalConfigStyleChanged(_cfgDefaultStyle.Value, Time.unscaledTime, CoopModBridge.IsInSession);
        }

        private void OnAudioPackConfigChanged(object sender, EventArgs e)
        {
            if (_destroyed || _cfgAudioPack == null)
                return;

            FireworkAudio.SetAudioMode(_cfgAudioPack.Value, Logger);
        }

        private void RegisterCoopMenuKeybinds()
        {
            if (_coop == null)
                return;

            _coop.RegisterKeybind(
                KeybindIdFireRocket,
                "Firework: Launch",
                KeyCode.U,
                allowNone: true,
                () => _cfgFireRocketKey.Value,
                key => WriteKeybindConfig(_cfgFireRocketKey, key));

            _coop.RegisterKeybind(
                KeybindIdFireShow,
                "Firework: Mortar show",
                KeyCode.J,
                allowNone: true,
                () => _cfgFireShowKey.Value,
                key => WriteKeybindConfig(_cfgFireShowKey, key));

            _coop.RegisterKeybind(
                KeybindIdCycleStyle,
                "Firework: Cycle style",
                KeyCode.Y,
                allowNone: true,
                () => _cfgCycleStyleKey.Value,
                key => WriteKeybindConfig(_cfgCycleStyleKey, key));
        }

        private void WriteKeybindConfig(ConfigEntry<KeyCode> entry, KeyCode key)
        {
            if (entry == null)
                return;
            _writingKeybindConfig = true;
            try
            {
                entry.Value = key;
                if (!Config.SaveOnConfigSet)
                    Config.Save();
            }
            finally
            {
                _writingKeybindConfig = false;
            }
        }

        private void OnKeybindConfigChanged(object sender, EventArgs e)
        {
            if (_destroyed || _writingKeybindConfig || _coop == null)
                return;

            _coop.NotifyKeybindChanged();
        }

        private bool IsGameplayInputAllowed()
        {
            return Application.isFocused &&
                   GameState.playing &&
                   !GameState.currentlyLoading &&
                   !GameState.inCursorMenu &&
                   GameState.inBed == null &&
                   !GameState.sleeping &&
                   !GameState.eyesFullyClosed &&
                   !GameState.recovering &&
                   !GameState.justStarted &&
                   GameState.currentShipyard == null &&
                   !GameState.shipyardUpdatingOrder &&
                   Time.timeScale > 0f &&
                   GUIUtility.keyboardControl == 0 &&
                   !FireworkCoords.IsExternalFreeCamActive() &&
                   FireworkCoords.IsOriginReady &&
                   !FireworkCoords.IsOriginShifting &&
                   (_coop == null || _coop.GetExternalUiBlocks() == CoopModBridge.UiBlockNone);
        }

        private void CycleSelectedStyle(bool inSession)
        {
            FireworkSelection next = _sessionState.CycleStyle(Time.unscaledTime, inSession);
            ShowToast("Firework: " + FireworkPalette.SelectionDisplayName(next), next, 2.5f);
        }

        private void TryFireLocalRocket()
        {
            if (Time.unscaledTime < _nextRocketAllowedAt || !FireworkCoords.IsOriginReady || FireworkCoords.IsOriginShifting)
                return;

            _coop.RunGuarded(() =>
            {
                Transform playerBody = FireworkCoords.ResolveLocalPlayerBody(_coop);
                if (playerBody == null)
                    return;

                bool inSession = CoopModBridge.IsInSession;
                if (_sessionState.PreferredStyleNetworkDirty)
                    FlushPendingMaintenance(forceFlushStyle: true, inSession: inSession);

                _nextRocketAllowedAt = Time.unscaledTime + Mathf.Clamp(_cfgRocketCooldownSeconds.Value, 0.25f, 15.0f);

                FireworkCoords.ComputeLaunchOriginAndDirection(_coop, playerBody, out Vector3 worldOrigin, out Vector3 worldDir, out bool fromBoat, out ushort boatIdx);
                Vector3 realOrigin = FireworkCoords.ToReal(worldOrigin);
                FireworkCoords.SampleCurrentWind(out float windX, out float windZ);

                uint rocketUid = GenerateNonZeroUid();
                FireworkStyle concreteStyle = FireworkPalette.ResolveStyleForRocket(_sessionState.SelectedStyle, rocketUid);

                FireworkLaunchData launch = FireworkProtocol.SanitizeLaunch(new FireworkLaunchData
                {
                    RocketUid = rocketUid,
                    Style = concreteStyle,
                    FromBoat = fromBoat,
                    BoatIndex = fromBoat ? boatIdx : FireworkProtocol.NoBoatIndex,
                    FiredAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    OriginReal = FireworkCoords.FromUnity(realOrigin),
                    Direction = FireworkCoords.FromUnity(worldDir),
                    WindX = windX,
                    WindZ = windZ,
                });

                _rocketDedup.TryMarkSeen(rocketUid);
                _visuals.SpawnRocket(
                    launch,
                    initialAgeSeconds: 0f,
                    playSounds: true,
                    audioVolume: _cfgFireworkVolume.Value,
                    lightIntensityMultiplier: _cfgLightIntensityMultiplier.Value,
                    speedOfSoundDelay: _cfgSpeedOfSoundDelay.Value,
                    particleScale: _cfgParticleScale.Value);

                if (inSession)
                {
                    byte[] payload = FireworkProtocol.EncodeLaunch(launch);
                    _coop.SendPacket(
                        routingTarget: CoopModBridge.RouteToAllSessionPeers,
                        messageId: FireworkProtocol.MsgFireworkLaunched,
                        rawPayload: payload,
                        reliable: true);

                    var stamp = Clock();
                    if (stamp.IsValid && _sessionState.ShouldPublishActiveEvent(isShow: false, Time.unscaledTime))
                    {
                        byte[] activeBlob = stamp.Wrap(FireworkProtocol.EncodeActiveRocketEvent(launch));
                        float ttlDur = FireworkPalette.TotalDurationSeconds(launch.Style);
                        if (_sessionState.LocalPlayerId != Guid.Empty)
                        {
                            if (_coop.SetState(
                                scope: CoopModBridge.ScopePlayer,
                                keyId: FireworkProtocol.KeyLastActiveEvent,
                                value: activeBlob,
                                playerId: _sessionState.LocalPlayerId,
                                visibility: CoopModBridge.VisibilityPublic))
                            {
                                _sessionState.RecordPublishedActiveEvent(ttlDur, isShow: false, Time.unscaledTime, activeBlob);
                                ObserveCachedPublication();
                            }
                        }
                        else
                        {
                            _sessionState.DeferActiveEventPublish(activeBlob, ttlDur, isShow: false, Time.unscaledTime);
                        }
                    }
                }

                ShowToast("Launched " + FireworkPalette.DisplayName(concreteStyle), (FireworkSelection)(byte)concreteStyle, 2.2f);
            });
        }

        private void TryStartLocalShow()
        {
            if (Time.unscaledTime < _nextShowAllowedAt || !FireworkCoords.IsOriginReady || FireworkCoords.IsOriginShifting)
                return;

            _coop.RunGuarded(() =>
            {
                Transform playerBody = FireworkCoords.ResolveLocalPlayerBody(_coop);
                if (playerBody == null)
                    return;

                bool inSession = CoopModBridge.IsInSession;
                if (_sessionState.PreferredStyleNetworkDirty)
                    FlushPendingMaintenance(forceFlushStyle: true, inSession: inSession);

                _nextShowAllowedAt = Time.unscaledTime + Mathf.Clamp(_cfgShowCooldownSeconds.Value, 1.0f, 30.0f);

                FireworkCoords.ComputeMortarPlacement(
                    _coop,
                    playerBody,
                    out Vector3 worldOrigin,
                    out float yawDeg,
                    out bool fromBoat,
                    out ushort boatIdx,
                    out Vector3 boatLocalPos);

                Vector3 realOrigin = FireworkCoords.ToReal(worldOrigin);
                FireworkCoords.SampleCurrentWind(out float windX, out float windZ);

                uint showUid = GenerateNonZeroUid();
                byte rocketCount = (byte)Mathf.Clamp(_cfgShowRocketCount.Value, FireworkProtocol.MinShowRockets, FireworkProtocol.MaxShowRockets);
                float intervalSec = Mathf.Clamp(_cfgShowIntervalSeconds.Value, FireworkProtocol.MinShowIntervalSec, FireworkProtocol.MaxShowIntervalSec);

                FireworkShowData show = FireworkProtocol.SanitizeShow(new FireworkShowData
                {
                    ShowUid = showUid,
                    Selection = _sessionState.SelectedStyle,
                    RocketCount = rocketCount,
                    FromBoat = fromBoat,
                    BoatIndex = fromBoat ? boatIdx : FireworkProtocol.NoBoatIndex,
                    StartedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    OriginReal = FireworkCoords.FromUnity(realOrigin),
                    BoatLocalPos = FireworkCoords.FromUnity(boatLocalPos),
                    YawDeg = yawDeg,
                    WindX = windX,
                    WindZ = windZ,
                    IntervalSec = intervalSec,
                });

                _showDedup.TryMarkSeen(showUid);
                _visuals.SpawnShow(
                    show,
                    initialAgeSeconds: 0f,
                    playAudio: true,
                    audioVolume: _cfgFireworkVolume.Value,
                    lightIntensityMultiplier: _cfgLightIntensityMultiplier.Value,
                    speedOfSoundDelay: _cfgSpeedOfSoundDelay.Value,
                    particleScale: _cfgParticleScale.Value);

                if (inSession)
                {
                    byte[] payload = FireworkProtocol.EncodeShow(show);
                    _coop.SendPacket(
                        routingTarget: CoopModBridge.RouteToAllSessionPeers,
                        messageId: FireworkProtocol.MsgFireworkShowStarted,
                        rawPayload: payload,
                        reliable: true);

                    var stamp = Clock();
                    if (stamp.IsValid)
                    {
                        byte[] activeBlob = stamp.Wrap(FireworkProtocol.EncodeActiveShowEvent(show));
                        float ttlDur = FireworkShowChoreographer.ComputeTotalShowDuration(show);
                        if (_sessionState.LocalPlayerId != Guid.Empty)
                        {
                            if (_coop.SetState(
                                scope: CoopModBridge.ScopePlayer,
                                keyId: FireworkProtocol.KeyLastActiveEvent,
                                value: activeBlob,
                                playerId: _sessionState.LocalPlayerId,
                                visibility: CoopModBridge.VisibilityPublic))
                            {
                                _sessionState.RecordPublishedActiveEvent(ttlDur, isShow: true, Time.unscaledTime, activeBlob);
                                ObserveCachedPublication();
                            }
                        }
                        else
                        {
                            _sessionState.DeferActiveEventPublish(activeBlob, ttlDur, isShow: true, Time.unscaledTime);
                        }
                    }
                }

                ShowToast("Mortar Show: " + FireworkPalette.SelectionDisplayName(show.Selection), show.Selection, 2.8f);
            });
        }

        private uint GenerateNonZeroUid()
        {
            _localSeq++;
            uint randBits = (uint)_uidRng.Next(1, 0x10000);
            uint uid = (randBits << 16) | (_localSeq & 0xFFFFu);
            return uid == 0u ? 1u : uid;
        }

        private void ShowToast(string text, FireworkSelection sel, float durationSec)
        {
            _toastText = text;
            _toastSelection = sel;
            _toastUntil = Time.unscaledTime + durationSec;
        }

        internal void OnRunnerGUI()
        {
            try
            {
                if (_destroyed || !GameState.playing)
                    return;
                Event ev = Event.current;
                if (ev == null || ev.type != EventType.Repaint)
                    return;
                if (string.IsNullOrEmpty(_toastText) || Time.unscaledTime > _toastUntil)
                    return;

                EnsureToastStyle();

                float fade = Mathf.Clamp01((_toastUntil - Time.unscaledTime) / 0.45f);
                FireworkRgb primary = FireworkPalette.SelectionSwatchPrimary(_toastSelection);
                FireworkRgb secondary = FireworkPalette.SelectionSwatchSecondary(_toastSelection);

                const float width = 320f;
                const float height = 34f;
                var rect = new Rect(Screen.width - width - 20f, Screen.height - height - 64f, width, height);

                Color prevColor = GUI.color;
                Color prevContent = GUI.contentColor;

                GUI.color = new Color(1f, 1f, 1f, 0.92f * fade);
                GUI.Box(rect, GUIContent.none, _toastBoxStyle);

                var swatchTop = new Rect(rect.x + 10f, rect.y + 10f, 7f, 14f);
                GUI.color = new Color(primary.R, primary.G, primary.B, fade);
                GUI.DrawTexture(swatchTop, Texture2D.whiteTexture);

                var swatchRight = new Rect(rect.x + 17f, rect.y + 10f, 7f, 14f);
                GUI.color = new Color(secondary.R, secondary.G, secondary.B, fade);
                GUI.DrawTexture(swatchRight, Texture2D.whiteTexture);

                GUI.color = Color.white;
                GUI.contentColor = new Color(1f, 1f, 1f, fade);
                var labelRect = new Rect(rect.x + 32f, rect.y, rect.width - 40f, rect.height);
                GUI.Label(labelRect, _toastText, _toastLabelStyle);

                GUI.contentColor = prevContent;
                GUI.color = prevColor;
            }
            catch
            {
            }
        }

        internal void OnRunnerApplicationQuit()
        {
            if (!_destroyed && _sessionState != null)
                FlushPendingMaintenance(forceFlushStyle: true, inSession: CoopModBridge.IsInSession);
        }

        private void EnsureToastStyle()
        {
            if (_toastBgTex == null)
            {
                _toastBgTex = new Texture2D(1, 1, TextureFormat.RGBA32, false)
                {
                    hideFlags = HideFlags.HideAndDontSave,
                };
                _toastBgTex.SetPixel(0, 0, new Color(0.11f, 0.08f, 0.09f, 0.86f));
                _toastBgTex.Apply();
            }

            if (_toastBoxStyle == null || _toastBoxStyle.normal.background == null)
            {
                _toastBoxStyle = new GUIStyle(GUI.skin.box);
                _toastBoxStyle.normal.background = _toastBgTex;
            }

            if (_toastLabelStyle == null)
            {
                _toastLabelStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 13,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleLeft,
                    wordWrap = false,
                };
                _toastLabelStyle.normal.textColor = new Color(0.97f, 0.92f, 0.82f, 1f);
            }
        }

        private void OnDestroy()
        {
            if (_destroyed) return;
            _destroyed = true;

            if (_sessionState != null)
                FlushPendingMaintenance(forceFlushStyle: true, inSession: false);

            if (_cfgDefaultStyle != null)
                _cfgDefaultStyle.SettingChanged -= OnDefaultStyleConfigChanged;
            if (_cfgAudioPack != null)
                _cfgAudioPack.SettingChanged -= OnAudioPackConfigChanged;
            if (_cfgFireRocketKey != null)
                _cfgFireRocketKey.SettingChanged -= OnKeybindConfigChanged;
            if (_cfgFireShowKey != null)
                _cfgFireShowKey.SettingChanged -= OnKeybindConfigChanged;
            if (_cfgCycleStyleKey != null)
                _cfgCycleStyleKey.SettingChanged -= OnKeybindConfigChanged;

            if (_coop != null)
            {
                _coop.UnregisterKeybind(KeybindIdFireRocket);
                _coop.UnregisterKeybind(KeybindIdFireShow);
                _coop.UnregisterKeybind(KeybindIdCycleStyle);
                if (_onSessionStartedHandler != null) _coop.SessionStarted -= _onSessionStartedHandler;
                if (_onSessionEndedHandler != null) _coop.SessionEnded -= _onSessionEndedHandler;
                if (_onStateChangedHandler != null) _coop.StateChanged -= _onStateChangedHandler;
            }

            _pendingQueue.Clear();
            _rocketDedup.Clear();
            _showDedup.Clear();
            _inboundRateLimiter.Clear();

            if (_runner != null)
            {
                _runner.Owner = null;
                Destroy(_runner.gameObject);
                _runner = null;
            }

            if (_visuals != null)
            {
                _visuals.Dispose();
                _visuals = null;
            }
            FireworkAudio.Dispose();

            if (_toastBgTex != null)
            {
                Destroy(_toastBgTex);
                _toastBgTex = null;
            }
        }

        [DefaultExecutionOrder(200)]
        private sealed class NewYearFireworksRunner : MonoBehaviour
        {
            internal NewYearFireworksPlugin Owner;

            private void Update()
            {
                if (Owner != null) Owner.OnRunnerUpdate();
            }

            private void LateUpdate()
            {
                if (Owner != null) Owner.OnRunnerLateUpdate();
            }

            private void OnGUI()
            {
                if (Owner != null) Owner.OnRunnerGUI();
            }

            private void OnApplicationQuit()
            {
                if (Owner != null) Owner.OnRunnerApplicationQuit();
            }
        }
    }
}
