using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using SailwindCoop.ModBridge;
using SailwindNewYearFireworks;
using SailwindNewYearFireworks.Core;
using SailwindNewYearFireworks.Visuals;

namespace FireworkSmoke
{
    [Serializable]
    internal sealed class SoloBridgeRunner : MarshalByRefObject
    {
        public void Execute(string gameDir)
        {
            string managedDir = Path.Combine(gameDir, "Sailwind_Data", "Managed");
            string bepDir = Path.Combine(gameDir, "BepInEx", "core");
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            AppDomain.CurrentDomain.AssemblyResolve += (s, args) =>
            {
                string dllName = new AssemblyName(args.Name).Name + ".dll";
                if (string.Equals(dllName, "SailwindCoop.dll", StringComparison.OrdinalIgnoreCase))
                    return null;
                string[] dirs = { baseDir, managedDir, bepDir };
                for (int i = 0; i < dirs.Length; i++)
                {
                    string candidate = Path.Combine(dirs[i], dllName);
                    if (File.Exists(candidate))
                        return Assembly.LoadFrom(candidate);
                }
                return null;
            };

            RunChecks();
        }

        private static void RunChecks()
        {
            if (CoopModBridge.IsCoopLoaded)
                throw new Exception("Expected IsCoopLoaded == false in isolated Solo AppDomain");
            if (CoopModBridge.IsInSession)
                throw new Exception("Expected IsInSession == false offline");
            if (CoopModBridge.TryGetNetworkRunTimeMs(out Guid run, out long ms) || run != Guid.Empty || ms != 0)
                throw new Exception("Solo cannot invent a server run or clock");
            if (CoopModBridge.Topology != CoopModBridge.TopologyOffline)
                throw new Exception("Expected TopologyOffline == 0");

            var bridge = new CoopModBridge(
                modGuid: "com.pander33.sailwind.newyearfireworks",
                displayName: "New Year Fireworks",
                modVersion: NewYearFireworksPlugin.ModVersion,
                schemaVersion: FireworkProtocol.SchemaVersion,
                requirementPolicy: CoopModBridge.PolicyClientOptional);

            if (!bridge.SimulatesBoat(0))
                throw new Exception("Solo SimulatesBoat must return true");
            if (!bridge.CanControlItem(1u))
                throw new Exception("Solo CanControlItem must return true");
            if (bridge.GetExternalUiBlocks() != CoopModBridge.UiBlockNone)
                throw new Exception("Solo GetExternalUiBlocks must return UiBlockNone");

            bridge.SendPacket(CoopModBridge.RouteToAllSessionPeers, FireworkProtocol.MsgFireworkLaunched, new byte[] { 1 }, reliable: true);
            bridge.SendPacket(CoopModBridge.RouteToAllSessionPeers, FireworkProtocol.MsgFireworkShowStarted, new byte[] { 2 }, reliable: true);

            Guid pid = Guid.NewGuid();
            // A stale cleanup CAS must leave a replacement launch in the same active-effect slot.
            ushort effectKey = FireworkProtocol.KeyLastActiveEvent;
            bridge.SetState(CoopModBridge.ScopePlayer, effectKey, new byte[] { 1 }, playerId: pid);
            if (!bridge.TryGetState(CoopModBridge.ScopePlayer, effectKey, out _, out uint oldRevision, playerId: pid))
                throw new Exception("fixture missing old active key");
            var lifetime = new FireworkSessionState(FireworkSelection.FestiveMix);
            lifetime.BeginSession(pid, false, FireworkSelection.FestiveMix);
            lifetime.OnLocalBaselineActiveEvent(1.0, 12f, false, 0f, oldRevision);
            bridge.SetState(CoopModBridge.ScopePlayer, effectKey, new byte[] { 2 }, playerId: pid);
            lifetime.PollMaintenance(40f, true, false, out _, out _, out bool due, out _);
            uint expiredRevision = lifetime.TakeCleanupRevision();
            if (!due || expiredRevision != oldRevision)
                throw new Exception("expiry lost its observed old revision");
            byte cleanup = 255;
            bridge.SubmitSingleCas(CoopModBridge.ScopePlayer, effectKey, null, expiredRevision,
                (req, op, status, revs, err) => cleanup = status, playerId: pid);
            if (cleanup != CoopModBridge.ReceiptConflict ||
                !bridge.TryGetState(CoopModBridge.ScopePlayer, effectKey, out byte[] stillActive, out _, playerId: pid) || stillActive[0] != 2)
                throw new Exception("stale own-effect cleanup erased a newer launch");
            // Now receive B as a proper own baseline. Its own expiry deletes only B.
            if (!bridge.TryGetState(CoopModBridge.ScopePlayer, effectKey, out _, out uint newerRevision, playerId: pid))
                throw new Exception("new baseline fixture missing");
            var foreign = Guid.NewGuid();
            bridge.SetState(CoopModBridge.ScopePlayer, effectKey, new byte[] { 3 }, playerId: foreign);
            lifetime.OnLocalBaselineActiveEvent(1.0, 12f, false, 41f, newerRevision);
            lifetime.PollMaintenance(82f, true, false, out _, out _, out due, out _);
            expiredRevision = lifetime.TakeCleanupRevision();
            if (!due || expiredRevision != newerRevision)
                throw new Exception("subsequent baseline lost its own revision");
            bridge.SubmitSingleCas(CoopModBridge.ScopePlayer, effectKey, null, expiredRevision,
                (req, op, status, revs, err) => cleanup = status, playerId: pid);
            if (cleanup != CoopModBridge.ReceiptApplied ||
                bridge.TryGetState(CoopModBridge.ScopePlayer, effectKey, out _, out _, playerId: pid) ||
                !bridge.TryGetState(CoopModBridge.ScopePlayer, effectKey, out byte[] other, out _, playerId: foreign) ||
                other[0] != 3)
                throw new Exception("subsequent cleanup changed foreign player state");
            bool sawStateChanged = false;
            bridge.StateChanged += (sc, kId, b, v, item, p, scene, rev, del, fromServ, isBase, val) =>
            {
                if (sc == CoopModBridge.ScopePlayer && kId == FireworkProtocol.KeyPreferredStyle && !del && val.Length == 2)
                    sawStateChanged = true;
            };

            byte[] pref = FireworkProtocol.EncodePreferredStyle(FireworkSelection.WillowSilver);
            if (!bridge.SetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, pref, playerId: pid, visibility: CoopModBridge.VisibilityOwnerOnly))
                throw new Exception("Solo SetState failed");
            if (!sawStateChanged)
                throw new Exception("Solo StateChanged did not fire");

            if (!bridge.TryGetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, out byte[] got, out uint rev, playerId: pid) ||
                got == null || got.Length != 2 || got[1] != (byte)FireworkSelection.WillowSilver)
                throw new Exception("Solo TryGetState mismatch");

            byte casStatus = 255;
            bridge.SubmitSingleCas(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, FireworkProtocol.EncodePreferredStyle(FireworkSelection.GrandFinale), rev,
                (req, opId, st, revs, err) => { casStatus = st; }, playerId: pid);
            if (casStatus != CoopModBridge.ReceiptApplied)
                throw new Exception("Expected solo CAS Applied=0, got " + casStatus);

            if (!bridge.SetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, null, playerId: pid))
                throw new Exception("Solo delete SetState(null) failed");
            if (bridge.TryGetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, out _, out _, playerId: pid))
                throw new Exception("Solo TryGetState should return false after delete");

            bool guardedRan = false;
            bridge.RunGuarded(() => { guardedRan = true; });
            bridge.RunGuarded(() => { throw new InvalidOperationException("solo guarded fault"); });
            if (!guardedRan)
                throw new Exception("Solo RunGuarded body did not run");
        }
    }

    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static string _gameDir;
        private static string _coopPluginPath;

        private static int Main(string[] args)
        {
            _gameDir = ResolveGameDir();
            RegisterAssemblyResolver();

            RunTest("Release assembly version matches BepInEx plugin metadata", TestReleaseVersion);
            RunTest("FireworkPalette cycling, styles & FestiveMix resolution", TestPalette);
            RunTest("FireworkProtocol launch round-trips, SanitizeLaunch & strict decoding", TestProtocolLaunchRoundTrips);
            RunTest("FireworkProtocol show round-trips, SanitizeShow & strict decoding", TestProtocolShowRoundTrips);
            RunTest("FireworkProtocol preferred style & active event wrapper", TestPreferredStyleAndActiveEvent);
            RunTest("FireworkShowChoreographer deterministic sequence & timing", TestShowChoreographer);
            RunTest("FireworkDeduplicator capacity, Contains & eviction", TestDeduplicator);
            RunTest("FireworkBallistics ascent, spiral taper, NaN guards & quench", TestBallistics);
            RunTest("Active expiry uses observed CAS revision and keeps newer state", TestOwnExpiryRevision);
            RunTest("Owned baseline expires by monotonic observation if no network clock arrives", TestOwnBaselineTimeout);
            RunTest("Persisted baseline applies live launch normalization", TestBaselineNormalization);
            RunTest("FireworkPendingQueue run clock, restart, duplicate, rocket & show skew and grace", TestPendingQueue);
            RunTest("FireworkSessionState anti-clobber, pre-session deferred show & dynamic TTL", TestSessionState);
            RunTest("FireworkInboundRateLimiter burst, refill, sender isolation & pruning", TestInboundRateLimiter);
            RunTest("CoopModBridge Solo/Offline fallback (isolated child AppDomain)", TestSoloBridgeChildDomain);
            RunTest("CoopModBridge binds the release as ClientOptional & loops back both live packets", TestLiveCoopBridgeBinding);
            RunTest("WavDecoder & all 9 embedded CC0 hybrid audio resources + variant picker", TestEmbeddedRealAudioAndWavDecoder);

            Console.WriteLine();
            Console.WriteLine("FireworkSmoke summary: " + _passed + " passed, " + _failed + " failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static void RunTest(string name, Action body)
        {
            try
            {
                body();
                _passed++;
                Console.WriteLine("[PASS] " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine("[FAIL] " + name + ": " + ex);
            }
        }

        private static void Assert(bool cond, string message)
        {
            if (!cond)
                throw new Exception(message);
        }

        private static void TestReleaseVersion()
        {
            var actual = typeof(FireworkProtocol).Assembly.GetName().Version;
            var expected = new Version(NewYearFireworksPlugin.ModVersion + ".0");
            Assert(expected.Equals(actual), "Assembly version " + actual + " does not match plugin version " + expected);
        }

        private static void TestPalette()
        {
            FireworkSelection s = FireworkSelection.ChrysanthemumGold;
            var seen = new List<FireworkSelection>();
            for (int i = 0; i < FireworkPalette.SelectionCount; i++)
            {
                Assert(FireworkPalette.IsValidSelection((byte)s), "Expected valid selection: " + s);
                Assert(!string.IsNullOrEmpty(FireworkPalette.SelectionDisplayName(s)), "Empty display name for " + s);
                FireworkRgb p = FireworkPalette.SelectionSwatchPrimary(s);
                FireworkRgb sec = FireworkPalette.SelectionSwatchSecondary(s);
                Assert(p.R >= 0f && p.G >= 0f && p.B >= 0f && sec.R >= 0f && sec.G >= 0f && sec.B >= 0f, "Invalid RGB");
                seen.Add(s);
                s = FireworkPalette.CycleNextSelection(s);
            }
            Assert(s == FireworkSelection.ChrysanthemumGold, "Expected CycleNextSelection to wrap back");
            Assert(seen.Count == 7, "Expected 7 distinct selection entries");
            Assert(!FireworkPalette.IsValidStyle(6), "Style 6 should be invalid (FestiveMix is selection only)");
            Assert(FireworkPalette.IsValidSelection(6), "Selection 6 (FestiveMix) must be valid");
            Assert(FireworkPalette.CycleNextSelection((FireworkSelection)99) == FireworkSelection.FestiveMix, "Invalid selection fallback");

            var resolved = new HashSet<FireworkStyle>();
            for (uint uid = 1u; uid <= 120u; uid++)
                resolved.Add(FireworkPalette.ResolveStyleForRocket(FireworkSelection.FestiveMix, uid * 7919u));
            Assert(resolved.Count == FireworkPalette.StyleCount, "FestiveMix should cover all 6 concrete styles");
        }

        private static void TestProtocolLaunchRoundTrips()
        {
            bool threwZeroUid = false;
            try
            {
                FireworkProtocol.EncodeLaunch(new FireworkLaunchData { RocketUid = 0u, Direction = new FireworkVec3(0f, 1f, 0f) });
            }
            catch (ArgumentOutOfRangeException)
            {
                threwZeroUid = true;
            }
            Assert(threwZeroUid, "EncodeLaunch must throw on RocketUid == 0");

            var extreme = new FireworkLaunchData
            {
                RocketUid = 999u,
                Style = (FireworkStyle)200,
                FromBoat = true,
                BoatIndex = FireworkProtocol.NoBoatIndex,
                FiredAtUtcMs = -50L,
                OriginReal = new FireworkVec3(float.NaN, 9000f, -2e7f),
                Direction = new FireworkVec3(1f, 0f, 0f),
                WindX = 120f,
                WindZ = float.PositiveInfinity,
            };
            FireworkLaunchData sanitized = FireworkProtocol.SanitizeLaunch(extreme);
            Assert(sanitized.Style == FireworkStyle.ChrysanthemumGold, "Sanitize Style fallback");
            Assert(!sanitized.FromBoat && sanitized.BoatIndex == FireworkProtocol.NoBoatIndex, "Sanitize boat canonicalization");
            Assert(sanitized.FiredAtUtcMs == 0L, "Sanitize negative timestamp");
            Assert(Math.Abs(sanitized.Direction.Y - FireworkProtocol.MinLaunchDirY) < 0.001f, "Sanitize min Direction.Y");
            Assert(Math.Abs(sanitized.WindX - FireworkProtocol.MaxWindComponent) < 0.001f, "Sanitize WindX");

            foreach (FireworkStyle st in Enum.GetValues(typeof(FireworkStyle)))
            {
                var input = new FireworkLaunchData
                {
                    RocketUid = 100u + (uint)st,
                    Style = st,
                    FromBoat = ((int)st % 2) == 0,
                    BoatIndex = ((int)st % 2) == 0 ? (ushort)(st + 2) : FireworkProtocol.NoBoatIndex,
                    FiredAtUtcMs = 1796540000000L + (int)st * 300L,
                    OriginReal = new FireworkVec3(-4521.5f + (int)st * 900f, 3.25f, 89123.75f),
                    Direction = new FireworkVec3(0.30f, 0.90f, -0.31622776f),
                    WindX = 18.5f,
                    WindZ = -12.0f,
                };

                byte[] wire = FireworkProtocol.EncodeLaunch(input);
                Assert(wire.Length == FireworkProtocol.LaunchPayloadBytes, "Expected 49-byte rocket wire payload");
                Assert(FireworkProtocol.TryDecodeLaunch(wire, out FireworkLaunchData decoded), "Round-trip failed for " + st);
                Assert(decoded.RocketUid == input.RocketUid && decoded.Style == input.Style, "Rocket identity mismatch");
                Assert(decoded.FromBoat == input.FromBoat && decoded.BoatIndex == input.BoatIndex, "Boat fields mismatch");
                Assert(Math.Abs(decoded.Direction.SqrMagnitude - 1.0f) < 0.001f, "Normalized direction check");

                Assert(!FireworkProtocol.TryDecodeLaunch(null, out _), "Null should fail");
                Assert(!FireworkProtocol.TryDecodeLaunch(new byte[48], out _), "48-byte should fail");
                Assert(!FireworkProtocol.TryDecodeLaunch(new byte[50], out _), "50-byte should fail");

                byte[] badStyle = (byte[])wire.Clone();
                badStyle[5] = 6; // FestiveMix is invalid on rocket launch
                Assert(!FireworkProtocol.TryDecodeLaunch(badStyle, out _), "Invalid rocket style 6 should fail");
            }
        }

        private static void TestProtocolShowRoundTrips()
        {
            bool threwZeroUid = false;
            try
            {
                FireworkProtocol.EncodeShow(new FireworkShowData { ShowUid = 0u });
            }
            catch (ArgumentOutOfRangeException)
            {
                threwZeroUid = true;
            }
            Assert(threwZeroUid, "EncodeShow must throw on ShowUid == 0");

            var input = new FireworkShowData
            {
                ShowUid = 7777u,
                Selection = FireworkSelection.FestiveMix,
                RocketCount = 12,
                FromBoat = true,
                BoatIndex = 3,
                StartedAtUtcMs = 1796540005000L,
                OriginReal = new FireworkVec3(1200f, 2.5f, -8400f),
                BoatLocalPos = new FireworkVec3(0.5f, 1.2f, 2.4f),
                YawDeg = 425.0f, // normalizes to 65
                WindX = 6.5f,
                WindZ = -3.2f,
                IntervalSec = 0.85f,
            };

            byte[] wire = FireworkProtocol.EncodeShow(input);
            Assert(wire.Length == FireworkProtocol.ShowPayloadBytes, "Expected 58-byte show wire payload");
            Assert(FireworkProtocol.TryDecodeShow(wire, out FireworkShowData decoded), "Show decode failed");
            Assert(decoded.ShowUid == 7777u && decoded.Selection == FireworkSelection.FestiveMix, "Show header mismatch");
            Assert(decoded.RocketCount == 12 && decoded.FromBoat && decoded.BoatIndex == 3, "Show boat mismatch");
            Assert(Math.Abs(decoded.YawDeg - 65.0f) < 0.01f, "Expected wrapped YawDeg=65, got " + decoded.YawDeg);
            Assert(Math.Abs(decoded.BoatLocalPos.Z - 2.4f) < 0.001f, "BoatLocalPos mismatch");

            Assert(!FireworkProtocol.TryDecodeShow(new byte[57], out _), "57-byte show should fail");
            Assert(!FireworkProtocol.TryDecodeShow(new byte[59], out _), "59-byte show should fail");

            byte[] badCount = (byte[])wire.Clone();
            badCount[6] = 2; // < MinShowRockets(3)
            Assert(!FireworkProtocol.TryDecodeShow(badCount, out _), "RocketCount=2 should fail");

            byte[] badInterval = (byte[])wire.Clone();
            Buffer.BlockCopy(BitConverter.GetBytes(0.05f), 0, badInterval, 54, 4);
            Assert(!FireworkProtocol.TryDecodeShow(badInterval, out _), "Too-small IntervalSec should fail");

            byte[] nonBoatWithLocalPos = (byte[])wire.Clone();
            nonBoatWithLocalPos[7] = 0;
            nonBoatWithLocalPos[8] = 0xFF;
            nonBoatWithLocalPos[9] = 0xFF;
            Assert(!FireworkProtocol.TryDecodeShow(nonBoatWithLocalPos, out _), "!FromBoat show with non-zero BoatLocalPos should fail");
        }

        private static void TestPreferredStyleAndActiveEvent()
        {
            foreach (FireworkSelection sel in Enum.GetValues(typeof(FireworkSelection)))
            {
                byte[] enc = FireworkProtocol.EncodePreferredStyle(sel);
                Assert(enc.Length == FireworkProtocol.PreferredStyleBytes, "Preferred style should be 2 bytes");
                Assert(FireworkProtocol.TryDecodePreferredStyle(enc, out FireworkSelection dec) && dec == sel, "Preferred style mismatch");
            }
            Assert(!FireworkProtocol.TryDecodePreferredStyle(new byte[] { 1, 99 }, out _), "Invalid selection byte should fail");

            var rocket = new FireworkLaunchData
            {
                RocketUid = 301u,
                Style = FireworkStyle.FrostStar,
                BoatIndex = FireworkProtocol.NoBoatIndex,
                FiredAtUtcMs = 5000L,
                Direction = new FireworkVec3(0f, 1f, 0f),
            };
            byte[] rEvent = FireworkProtocol.EncodeActiveRocketEvent(rocket);
            Assert(rEvent.Length == FireworkProtocol.ActiveRocketEventBytes, "Active rocket event must be 50 bytes");
            Assert(FireworkProtocol.TryDecodeActiveEvent(rEvent, out FireworkActiveEventKind kindR, out FireworkLaunchData outR, out _),
                "Active rocket decode failed");
            Assert(kindR == FireworkActiveEventKind.Rocket && outR.RocketUid == 301u, "Active rocket mismatch");

            var show = new FireworkShowData
            {
                ShowUid = 401u,
                Selection = FireworkSelection.FestiveMix,
                RocketCount = 12,
                BoatIndex = FireworkProtocol.NoBoatIndex,
                StartedAtUtcMs = 6000L,
                IntervalSec = 0.85f,
            };
            byte[] sEvent = FireworkProtocol.EncodeActiveShowEvent(show);
            Assert(sEvent.Length == FireworkProtocol.ActiveShowEventBytes, "Active show event must be 59 bytes");
            Assert(FireworkProtocol.TryDecodeActiveEvent(sEvent, out FireworkActiveEventKind kindS, out _, out FireworkShowData outS),
                "Active show decode failed");
            Assert(kindS == FireworkActiveEventKind.Show && outS.ShowUid == 401u, "Active show mismatch");

            Assert(!FireworkProtocol.TryDecodeActiveEvent(new byte[] { 3, 1, 2 }, out _, out _, out _), "Unknown event kind must fail");
        }

        private static void TestShowChoreographer()
        {
            var show = new FireworkShowData
            {
                ShowUid = 12345u,
                Selection = FireworkSelection.FestiveMix,
                RocketCount = 12,
                BoatIndex = FireworkProtocol.NoBoatIndex,
                StartedAtUtcMs = 1000L,
                IntervalSec = 0.85f,
            };

            float prevTime = 0f;
            var uids = new HashSet<uint>();
            for (int i = 0; i < show.RocketCount; i++)
            {
                FireworkShowChoreographer.GetRocketSpec(show, i, out uint childUid, out FireworkStyle style, out float fireAt, out _, out float pitch, out _);
                Assert(childUid != 0u && uids.Add(childUid), "Child rocket UID must be non-zero & unique");
                Assert(fireAt > prevTime, "Fire offsets must strictly increase");
                Assert(pitch >= 70f && pitch <= 88f, "Pitch out of expected sky range");
                if (i == show.RocketCount - 1)
                    Assert(style == FireworkStyle.GrandFinale, "Final FestiveMix rocket must be GrandFinale");
                prevTime = fireAt;
            }

            float dur = FireworkShowChoreographer.ComputeTotalShowDuration(show);
            Assert(dur > 14f && dur < 25f, "Unexpected total show duration: " + dur);

            FireworkVec3 dir = FireworkShowChoreographer.BuildLaunchDirection(90f, 0f, 60f);
            Assert(Math.Abs(dir.SqrMagnitude - 1.0f) < 0.001f && dir.X > 0.45f && dir.Y > 0.85f, "Launch direction yaw/pitch mismatch");
        }

        private static void TestDeduplicator()
        {
            var dedup = new FireworkDeduplicator(64);
            Assert(!dedup.TryMarkSeen(0u), "0 UID rejected");
            Assert(dedup.TryMarkSeen(1u) && dedup.Contains(1u) && !dedup.TryMarkSeen(1u), "Basic insert/dup check");
            for (uint uid = 2u; uid <= 65u; uid++)
                Assert(dedup.TryMarkSeen(uid), "Insert " + uid);
            Assert(dedup.TryMarkSeen(1u), "UID 1 should be evicted past capacity");
            dedup.Clear();
            Assert(!dedup.Contains(65u), "Clear resets set");
        }

        private static void TestBallistics()
        {
            var launch = new FireworkLaunchData
            {
                RocketUid = 42u,
                Style = FireworkStyle.GrandFinale,
                FromBoat = true,
                BoatIndex = 0,
                FiredAtUtcMs = 1000L,
                OriginReal = new FireworkVec3(100f, 3.0f, -200f),
                Direction = new FireworkVec3(0.15f, 0.96f, 0.236f),
                WindX = 10f,
                WindZ = -6f,
            };

            float ascentDur = FireworkPalette.AscentDurationSeconds(launch.Style);
            FireworkAscentSample start = FireworkBallistics.EvaluateAscent(launch, 0f);
            FireworkAscentSample mid = FireworkBallistics.EvaluateAscent(launch, ascentDur * 0.5f);
            FireworkAscentSample justBefore = FireworkBallistics.EvaluateAscent(launch, ascentDur - 0.0005f);
            FireworkAscentSample atApex = FireworkBallistics.EvaluateAscent(launch, ascentDur);
            FireworkVec3 exactApex = FireworkBallistics.EvaluateApex(launch);

            Assert(Math.Abs(start.RealPosition.X - launch.OriginReal.X) < 0.01f, "Origin continuity at t=0");
            Assert(!mid.Detonated && mid.RealPosition.Y > 40f, "Mid ascent altitude check");
            Assert(!justBefore.Detonated && atApex.Detonated, "Detonation boundary check");
            Assert(exactApex.Y > 75f && exactApex.Y < 110f, "Expected apex altitude in 75..110 m, got " + exactApex.Y);
            Assert(Math.Abs(justBefore.RealPosition.Y - exactApex.Y) < 0.25f, "Smooth arrival at apex");

            FireworkAscentSample nanSample = FireworkBallistics.EvaluateAscent(launch, float.NaN);
            Assert(nanSample.Quenched && !float.IsNaN(nanSample.RealPosition.X), "NaN guard failed");

            var seaLevelShot = new FireworkLaunchData
            {
                RocketUid = 55u,
                Style = FireworkStyle.PeonyFestive,
                OriginReal = new FireworkVec3(0f, -20f, 0f),
                Direction = new FireworkVec3(0.936f, 0.35f, 0f),
            };
            FireworkAscentSample quenched = FireworkBallistics.EvaluateAscent(seaLevelShot, 0.22f);
            Assert(quenched.Quenched, "Low underwater origin should quench");
        }

        private static void TestOwnExpiryRevision()
        {
            Guid pid = Guid.NewGuid();
            var state = new FireworkSessionState(FireworkSelection.FestiveMix);
            state.BeginSession(pid, false, FireworkSelection.FestiveMix);
            var arm = typeof(FireworkSessionState).GetMethod("OnLocalBaselineActiveEvent", new[] { typeof(double), typeof(float), typeof(bool), typeof(float), typeof(uint) });
            var take = typeof(FireworkSessionState).GetMethod("TakeCleanupRevision");
            Assert(arm != null && take != null, "cleanup timer must carry the actual baseline revision until CAS");
            void Arm(double age, float at, uint rev) => arm.Invoke(state, new object[] { age, 12f, false, at, rev });
            uint Take(float at)
            {
                state.PollMaintenance(at, true, false, out _, out _, out bool clear, out _);
                return clear ? (uint)take.Invoke(state, null) : 0u;
            }
            // Baseline revision 7 is active on a synchronized clock. Before its timer fires,
            // server commits a different active effect at revision 8; CAS(7) cannot erase it.
            Arm(1, 0, 7);
            uint currentRevision = 8; byte[] serverValue = { 8 };
            uint expired = Take(40);
            if (expired == currentRevision) serverValue = null;
            Assert(expired == 7 && serverValue != null, "active baseline expiration must target rev7, not latest rev8");
            Assert(Take(41) == 0, "expired witness is one-shot");

            // A subsequent baseline from that same key is now tracked separately.
            Arm(1, 42, 8);
            Assert(Take(43) == 0 && Take(80) == 8, "subsequent baseline has its own expiration revision");
            Arm(1, 81, 9);
            Arm(1, 82, 10);
            Assert(Take(120) == 10, "newer baseline replaces previous baseline timer and witness");

            // A locally published payload gains its witness only from a matching own-owner state
            // acknowledgement. Foreign or unrelated state must not be captured.
            var record = typeof(FireworkSessionState).GetMethod("RecordPublishedActiveEvent");
            var observe = typeof(FireworkSessionState).GetMethod("ObserveActivePublication");
            Assert(observe != null, "publication cleanup needs committed revision witness");
            byte[] local = { 1, 2, 3 };
            Arm(1, 120, 11);
            record.Invoke(state, new object[] { 12f, false, 121f, local });
            observe.Invoke(state, new object[] { Guid.NewGuid(), 11u, local });
            observe.Invoke(state, new object[] { pid, 12u, new byte[] { 9 } });
            observe.Invoke(state, new object[] { pid, 13u, local });
            observe.Invoke(state, new object[] { pid, 14u, new byte[] { 9 } });
            Assert(Take(160) == 13, "normal local publication expires only its confirmed own revision");
            record.Invoke(state, new object[] { 12f, false, 161f, local });
            Arm(1, 162, 15);
            Assert(Take(200) == 0, "unconfirmed local publish must not take another baseline revision");
            Arm(100, 201, 16); // expired A's deletion was queued
            Arm(1, 202, 17);   // B arrives before maintenance
            Assert(Take(203) == 0 && Take(240) == 17, "stale baseline A cannot force immediate retirement of active B");
        }

        private static void TestOwnBaselineTimeout()
        {
            var run = Guid.NewGuid();
            var stamp = new EffectRunStamp(run, 1000);
            var resolver = typeof(EffectRunStamp).GetMethod("TryResolveOwnBaseline");
            Assert(resolver != null, "owned C1 baseline with no network clock must have a finite lifetime");
            object[] args = { default(EffectRunStamp), 15d, 15d, 30d, 0d };
            Assert(!(bool)resolver.Invoke(stamp, args), "await first clock instead of guessing at admission");
            args[2] = 45.01d;
            Assert((bool)resolver.Invoke(stamp, args) && (double)args[4] < 0, "expired no-clock baseline must be retired");
            args[0] = new EffectRunStamp(run, 2500);
            args[2] = 16.5d;
            Assert((bool)resolver.Invoke(stamp, args) && (double)args[4] == 1.5d, "clock arrives within TTL: resolve normal age");
            args[0] = new EffectRunStamp(Guid.NewGuid(), 2500);
            Assert((bool)resolver.Invoke(stamp, args) && (double)args[4] < 0, "other server run is stale");
            args[0] = new EffectRunStamp(run, 2500);
            args[2] = 46d;
            Assert((bool)resolver.Invoke(stamp, args) && (double)args[4] < 0, "clock arriving after local TTL cannot revive");
        }

        private static void TestBaselineNormalization()
        {
            var run = Guid.NewGuid();
            var data = new FireworkLaunchData
            {
                RocketUid = 94, Style = FireworkStyle.PeonyFestive,
                OriginReal = new FireworkVec3(0, 5, 0), Direction = new FireworkVec3(0, 1, 0),
            };
            var raw = FireworkProtocol.EncodeActiveRocketEvent(data);
            // Direction Y .345 passes wire validation (.34) but launch physics floors it to .35.
            int dir = 30;
            Buffer.BlockCopy(BitConverter.GetBytes((float)Math.Sqrt(1 - .345 * .345)), 0, raw, dir, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(.345f), 0, raw, dir + 4, 4);
            byte[] baseline = new EffectRunStamp(run, 250).Wrap(raw);
            var decoder = typeof(FireworkProtocol).GetMethod("TryDecodeBaseline");
            Assert(decoder != null, "state envelope must expose the same sanitizing decode as the live path");
            object[] args = { baseline, default(EffectRunStamp), default(FireworkActiveEventKind), default(FireworkLaunchData), default(FireworkShowData) };
            Assert((bool)decoder.Invoke(null, args), "accept legal borderline input");
            var decoded = (FireworkLaunchData)args[3];
            Assert(Math.Abs(decoded.Direction.Y - FireworkProtocol.MinLaunchDirY) < .00001, "normalize before playback");
            args[0] = new byte[] { 0xC1 };
            Assert(!(bool)decoder.Invoke(null, args), "refuse truncated envelope");
        }

        private static void TestPendingQueue()
        {
            var rocketDedup = new FireworkDeduplicator(256);
            var showDedup = new FireworkDeduplicator(64);
            Guid run = Guid.NewGuid();
            EffectRunStamp Stamp(long t) => new EffectRunStamp(run, t);
            var queue = new FireworkPendingQueue();

            var boatReal = new FireworkVec3(50000f, 3f, 50000f);
            var preTeleport = new FireworkVec3(0f, 3f, 0f);

            var rocket = new FireworkLaunchData
            {
                RocketUid = 701u,
                Style = FireworkStyle.ChrysanthemumGold,
                OriginReal = new FireworkVec3(50010f, 3f, 50010f),
                Direction = new FireworkVec3(0f, 1f, 0f),
                FiredAtUtcMs = 100_000L,
            };

            // The same one-second-old launch must render at age 1 regardless of sender wall clock.
            foreach (int skewMs in new[] { -30_000, -1000, 0, 1000, 30_000 })
            {
                var skewedLaunch = rocket;
                skewedLaunch.FiredAtUtcMs = 100_000L + skewMs;
                var skewQueue = new FireworkPendingQueue();
                float observedAge = -1f;
                byte[] live = FireworkProtocol.EncodeActiveRocketEvent(skewedLaunch);
                byte[] stamped = Stamp(100_000L).Wrap(live);
                Assert(EffectRunStamp.TryUnwrap(stamped, out var launchedAt, out var body), "decode state envelope");
                Assert(!EffectRunStamp.TryUnwrap(live, out _, out _) &&
                    !FireworkProtocol.TryDecodeActiveEvent(stamped, out _, out _, out _), "old/new readers must not confuse state and live formats");
                Assert(FireworkProtocol.TryDecodeActiveEvent(body, out _, out skewedLaunch, out _), "preserve current payload");
                skewQueue.EnqueueRocket(skewedLaunch, true, 0, null, launchedAt);
                skewQueue.DrainReady(true, Stamp(101_000L), 0, boatReal, 8000, null, null, (l, age, sfx) => { observedAge = age; return true; }, null);
                Assert(Math.Abs(observedAge - 1f) < 0.001f, "late join: wrong age at wall skew " + skewMs + ": " + observedAge);
            }

            // No sample yet: defer. Same tick in a new server run: discard, without marking
            // the UID. A real live arrival remains playable and is delivered exactly once.
            var restart = new FireworkPendingQueue();
            var seen = new FireworkDeduplicator(64);
            Assert(!restart.EnqueueRocket(rocket, true, 0, seen), "no clock on legacy baseline");
            Assert(restart.EnqueueRocket(rocket, true, 0, seen, Stamp(100_000)), "stamp a join baseline");
            int delivered = 0;
            void Drain(EffectRunStamp clock) => restart.DrainReady(true, clock, 0, boatReal, 8000, seen, null, (l, age, sfx) => { delivered++; return true; }, null);
            Drain(default);
            Assert(restart.Count == 1 && delivered == 0, "wait for network clock");
            Drain(new EffectRunStamp(Guid.NewGuid(), 101_000));
            Assert(restart.Count == 0 && delivered == 0 && !seen.Contains(rocket.RocketUid), "server restart cannot replay previous run");
            restart.EnqueueRocket(rocket, true, 0, seen, Stamp(1_000));
            Drain(Stamp(101_000));
            Assert(restart.Count == 0 && delivered == 0, "same run, truly expired");
            restart.EnqueueRocket(rocket, true, 0, seen, Stamp(100_000));
            Assert(restart.EnqueueRocket(rocket, false, 0, seen), "live wins over queued baseline");
            Drain(default);
            Assert(!restart.EnqueueRocket(rocket, true, 0, seen, Stamp(100_000)) && delivered == 1, "late baseline cannot duplicate live");

            Assert(queue.EnqueueRocket(rocket, isBaseline: true, nowRealtimeSec: 1.0, dedup: rocketDedup, stamp: Stamp(100_000L)), "Enqueue baseline rocket");
            int spawnedRockets = 0;
            queue.DrainReady(false, Stamp(102_000L), 1.0, preTeleport, 8000f, rocketDedup, showDedup, (l, age, sfx) => { spawnedRockets++; return true; }, null);
            Assert(spawnedRockets == 0 && queue.Count == 1 && !rocketDedup.Contains(701u), "Loading frame preserves queue");

            for (int f = 0; f < 3; f++)
                queue.DrainReady(true, Stamp(102_000L), 1.1 + f * 0.1, preTeleport, 8000f, rocketDedup, showDedup, (l, age, sfx) => { spawnedRockets++; return true; }, null);
            Assert(spawnedRockets == 0 && queue.Count == 1, "Pre-teleport grace window keeps distant baseline");

            float spawnAge = -1f;
            bool spawnSfx = true;
            queue.DrainReady(true, Stamp(102_500L), 1.5, boatReal, 8000f, rocketDedup, showDedup, (l, age, sfx) => { spawnedRockets++; spawnAge = age; spawnSfx = sfx; return true; }, null);
            Assert(spawnedRockets == 1 && Math.Abs(spawnAge - 2.5f) < 0.01f && !spawnSfx && queue.Count == 0 && rocketDedup.Contains(701u), "Post-teleport rocket drain");

            // Identical numeric UID across rocket vs show does NOT collide
            var sameIdShow = new FireworkShowData
            {
                ShowUid = 701u,
                Selection = FireworkSelection.FestiveMix,
                RocketCount = 12,
                OriginReal = boatReal,
                StartedAtUtcMs = 103_000L,
                IntervalSec = 0.85f,
            };
            Assert(queue.EnqueueShow(sameIdShow, isBaseline: false, nowRealtimeSec: 2.0, dedup: showDedup), "Same numeric UID across rocket/show must not collide");
            int sameIdSpawned = 0;
            queue.DrainReady(true, Stamp(103_200L), 2.2, boatReal, 8000f, rocketDedup, showDedup, null, (sh, age, sfx) => { sameIdSpawned++; return true; });
            Assert(sameIdSpawned == 1 && showDedup.Contains(701u), "Show UID 701 should spawn independently of Rocket UID 701");

            var joinedShow = new FireworkPendingQueue();
            var joinedShows = new FireworkDeduplicator(64);
            Assert(EffectRunStamp.TryUnwrap(Stamp(100_000).Wrap(FireworkProtocol.EncodeActiveShowEvent(sameIdShow)), out var showStamp, out var showBody) &&
                FireworkProtocol.TryDecodeActiveEvent(showBody, out _, out _, out _), "decode stamped show");
            sameIdShow.StartedAtUtcMs += 30_000;
            Assert(joinedShow.EnqueueShow(sameIdShow, true, 3, joinedShows, showStamp), "late show with wall clock skew");
            float showAge = -1;
            joinedShow.DrainReady(true, Stamp(101_000), 3, boatReal, 8000, null, joinedShows, null,
                (sh, age, sound) => { showAge = age; return true; });
            Assert(Math.Abs(showAge - 1f) < 0.001f, "late show age is server time");

            // Mortar show deferred live at 12 km until ship sails within 8 km; flooding 300 rocket UIDs does not evict active show dedup
            var distantShow = new FireworkShowData
            {
                ShowUid = 801u,
                Selection = FireworkSelection.FestiveMix,
                RocketCount = 12,
                OriginReal = new FireworkVec3(62000f, 3f, 50000f),
                StartedAtUtcMs = 110_000L,
                IntervalSec = 0.85f,
            };
            Assert(queue.EnqueueShow(distantShow, isBaseline: false, nowRealtimeSec: 10.0, dedup: showDedup), "Enqueue distant live show");
            for (uint uid = 1000u; uid < 1300u; uid++)
                rocketDedup.TryMarkSeen(uid);
            Assert(showDedup.Contains(701u), "Rocket flood must not evict show deduplicator");

            int spawnedShows = 0;
            for (int f = 0; f < 20; f++)
                queue.DrainReady(true, Stamp(110_000L), 10.0 + f * 0.25, boatReal, 8000f, rocketDedup, showDedup, null, (sh, age, sfx) => { spawnedShows++; return true; });
            Assert(spawnedShows == 0 && queue.Count == 1 && !showDedup.Contains(801u), "Live 12 km show stays queued");

            queue.DrainReady(true, Stamp(116_000L), 16.0, new FireworkVec3(55000f, 3f, 50000f), 8000f, rocketDedup, showDedup, null, (sh, age, sfx) => { spawnedShows++; return true; });
            Assert(spawnedShows == 1 && queue.Count == 0 && showDedup.Contains(801u), "Live show spawns once inside 8 km");
        }

        private static void TestSessionState()
        {
            Guid pid = Guid.NewGuid();
            var state = new FireworkSessionState(FireworkSelection.FestiveMix);

            state.BeginSession(pid, hasServerStyle: false, serverStyle: FireworkSelection.FestiveMix);
            state.PollMaintenance(10f, true, true, out bool flushNet, out _, out _, out byte[] defEv);
            Assert(!flushNet && defEv == null, "BeginSession without server style must not clobber");

            Assert(state.OnRemotePreferredStyle(pid, FireworkSelection.FrostStar, isBaseline: true, fromServerPlugin: false),
                "Late baseline should restore FrostStar");
            Assert(state.SelectedStyle == FireworkSelection.FrostStar, "SelectedStyle mismatch");

            state.CycleStyle(10.0f, true); // -> CrackleRainbow
            Assert(!state.OnRemotePreferredStyle(pid, FireworkSelection.FrostStar, isBaseline: false, fromServerPlugin: false),
                "Self-echo ignored");
            Assert(!state.OnRemotePreferredStyle(pid, FireworkSelection.WillowSilver, isBaseline: true, fromServerPlugin: false),
                "Dirty state blocks stale baseline");

            state.PollMaintenance(10.50f, true, false, out flushNet, out bool flushCfg, out _, out _);
            Assert(flushNet && !flushCfg, "Network debounce at 0.45s");
            state.PollMaintenance(11.30f, true, false, out flushNet, out flushCfg, out _, out _);
            Assert(!flushNet && flushCfg, "Config debounce at 1.25s");

            // Dynamic TTL for show (say 18s) protects KeyLastActiveEvent from single-rocket clobber while show is active
            state.RecordPublishedActiveEvent(18.0f, isShow: true, 20.0f);
            Assert(!state.ShouldPublishActiveEvent(isShow: false, 25.0f), "Single rocket must not clobber active show in KeyLastActiveEvent");
            Assert(state.ShouldPublishActiveEvent(isShow: true, 25.0f), "New show may replace prior active show");
            Assert(state.ShouldPublishActiveEvent(isShow: false, 38.5f), "Single rocket allowed once show duration ends");

            state.RecordPublishedActiveEvent(6.0f, isShow: false, 21.0f);
            state.PollMaintenance(30.0f, true, false, out _, out _, out bool clearEv, out _);
            Assert(!clearEv, "Longer show TTL must not be shortened by subsequent rocket");
            state.PollMaintenance(40.0f, true, false, out _, out _, out clearEv, out _);
            Assert(clearEv, "Show TTL should trigger delete after duration + padding");

            // Pre-SessionStarted deferred show survives BeginSession without being clobbered by a rocket
            state.EndSession();
            state.DeferActiveEventPublish(new byte[] { 2, 1, 2 }, 16.0f, isShow: true, 50.0f);
            state.BeginSession(pid, hasServerStyle: false, serverStyle: FireworkSelection.FestiveMix);
            Assert(!state.ShouldPublishActiveEvent(isShow: false, 51.0f), "Pre-session deferred show must remain protected across BeginSession");
            state.PollMaintenance(51.5f, true, false, out _, out _, out _, out byte[] flushedDeferred);
            Assert(flushedDeferred != null && flushedDeferred.Length == 3, "Deferred show should flush after BeginSession");
            Assert(!state.ShouldPublishActiveEvent(isShow: false, 52.0f), "Flushed show must keep protecting KeyLastActiveEvent");

            // Aborted pre-session join resets active show suppression cleanly when inSession returns false
            state.EndSession();
            state.DeferActiveEventPublish(new byte[] { 2, 4, 5 }, 16.0f, isShow: true, 70.0f);
            state.PollMaintenance(70.5f, inSession: false, forceFlushStyle: false, out _, out _, out _, out byte[] droppedEv);
            Assert(droppedEv == null, "Offline maintenance must drop deferred event");
            Assert(state.ShouldPublishActiveEvent(isShow: false, 71.0f), "Aborted pre-session join must clear active show suppression");
        }

        private static void TestInboundRateLimiter()
        {
            var limiter = new FireworkInboundRateLimiter();

            // 6-rocket burst allowed, 7th dropped, refills at 2/sec
            for (int i = 0; i < 6; i++)
                Assert(limiter.AllowRocket(2u, 10.0), "Rocket burst " + i + " should be allowed");
            Assert(!limiter.AllowRocket(2u, 10.0), "7th immediate rocket from same sender must be throttled");

            // Separate sender is unaffected
            Assert(limiter.AllowRocket(3u, 10.0), "Independent sender must not be throttled");

            // Refill after 1.0s yields 2 tokens
            Assert(limiter.AllowRocket(2u, 11.0) && limiter.AllowRocket(2u, 11.0), "Expected 2 refilled rockets after 1.0s");
            Assert(!limiter.AllowRocket(2u, 11.0), "3rd rocket at 11.0s should throttle again");

            // Shows: 2 burst allowed, 3rd dropped, refills after 3.0s
            Assert(limiter.AllowShow(2u, 10.0) && limiter.AllowShow(2u, 10.0), "2-show burst allowed");
            Assert(!limiter.AllowShow(2u, 10.0), "3rd immediate show dropped");
            Assert(limiter.AllowShow(2u, 13.1), "Show token refills after 3.0s");

            // Bounded sender cap pruning
            for (uint s = 100u; s < 300u; s++)
                limiter.AllowRocket(s, 20.0 + s * 0.01);
            Assert(limiter.TrackedSenderCount <= FireworkInboundRateLimiter.MaxTrackedSenders, "Tracked senders must stay bounded");

            limiter.Clear();
            Assert(limiter.TrackedSenderCount == 0 && limiter.AllowRocket(2u, 0.0), "Clear resets all rate buckets");
        }

        private static void TestSoloBridgeChildDomain()
        {
            string exeDir = Path.GetDirectoryName(typeof(Program).Assembly.Location);
            var setup = new AppDomainSetup { ApplicationBase = exeDir };
            AppDomain soloDomain = AppDomain.CreateDomain("FireworkSmoke_SoloBridge", null, setup);
            try
            {
                var runner = (SoloBridgeRunner)soloDomain.CreateInstanceAndUnwrap(
                    typeof(SoloBridgeRunner).Assembly.FullName,
                    typeof(SoloBridgeRunner).FullName);
                runner.Execute(_gameDir);
            }
            finally
            {
                AppDomain.Unload(soloDomain);
            }
        }

        private static void TestLiveCoopBridgeBinding()
        {
            string coopDll = ResolveCoopPluginPath();
            Assert(!string.IsNullOrEmpty(coopDll) && File.Exists(coopDll),
                "SailwindCoop.dll (Protocol 134+) not found.");

            _coopPluginPath = coopDll;
            Assembly coopAsm = Assembly.LoadFrom(coopDll);

            Assert(CoopModBridge.IsCoopLoaded, "Expected CoopModBridge.IsCoopLoaded == true after loading " + coopDll);
            Assert(CoopModBridge.BridgeApiVersion >= 1, "Expected BridgeApiVersion >= 1, got " + CoopModBridge.BridgeApiVersion);
            if (CoopModBridge.BridgeApiVersion >= 2)
                Assert(CoopModBridge.HasBridgeV2, "Expected HasBridgeV2 == true on BridgeApiVersion >= 2");

            var bridge = new CoopModBridge(
                modGuid: "com.pander33.sailwind.newyearfireworks",
                displayName: "New Year Fireworks",
                modVersion: NewYearFireworksPlugin.ModVersion,
                schemaVersion: FireworkProtocol.SchemaVersion,
                requirementPolicy: CoopModBridge.PolicyClientOptional);

            Assert(bridge.ModId != 0u, "Expected non-zero CRC32 ModId from SailwindCoop");

            byte[] receivedRocket = null;
            byte[] receivedShow = null;
            Assert(bridge.RegisterPacketHandler(FireworkProtocol.MsgFireworkLaunched, true, (senderNet, msgId, reliable, payload) =>
            {
                receivedRocket = payload;
            }), "Register rocket packet handler");
            Assert(bridge.RegisterPacketHandler(FireworkProtocol.MsgFireworkShowStarted, true, (senderNet, msgId, reliable, payload) =>
            {
                receivedShow = payload;
            }), "Register show packet handler");

            Type modApiType = coopAsm.GetType("SailwindCoop.ModApi.CoopModApi", throwOnError: true);
            MethodInfo tryGetHandle = modApiType.GetMethod("TryGetModHandle", BindingFlags.Public | BindingFlags.Static);
            object[] args = { "com.pander33.sailwind.newyearfireworks", null };
            bool found = (bool)tryGetHandle.Invoke(null, args);
            Assert(found && args[1] != null, "Expected CoopModApi.TryGetModHandle to find New Year Fireworks handle");

            object handle = args[1];
            FieldInfo specField = handle.GetType().GetField("Spec", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            object spec = specField != null ? specField.GetValue(handle) : null;
            Assert(spec != null, "Expected ModRegistrationSpec on handle");
            object version = spec.GetType().GetProperty("ModVersion")?.GetValue(spec, null);
            Assert(string.Equals(version as string, NewYearFireworksPlugin.ModVersion, StringComparison.Ordinal), "Expected actual release version in registered mod");
            object req = spec.GetType().GetProperty("Requirement")?.GetValue(spec, null);
            Assert(string.Equals(req?.ToString(), "ClientOptional", StringComparison.Ordinal), "Expected ClientOptional policy");

            // State store round-trip
            Guid pid = Guid.NewGuid();
            byte[] prefBytes = FireworkProtocol.EncodePreferredStyle(FireworkSelection.GrandFinale);
            Assert(bridge.SetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, prefBytes, playerId: pid, visibility: CoopModBridge.VisibilityOwnerOnly),
                "Bound SetState failed");
            Assert(bridge.TryGetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, out byte[] gotPref, out _, playerId: pid) &&
                   FireworkProtocol.TryDecodePreferredStyle(gotPref, out FireworkSelection parsedPref) &&
                   parsedPref == FireworkSelection.GrandFinale,
                "Bound TryGetState style mismatch");
            Assert(bridge.SetState(CoopModBridge.ScopePlayer, FireworkProtocol.KeyPreferredStyle, null, playerId: pid),
                "Bound SetState delete failed");

            // Loopback both Rocket and Show packets through ModApiRuntime.Tick
            byte[] rocketPayload = FireworkProtocol.EncodeLaunch(new FireworkLaunchData
            {
                RocketUid = 512u,
                Style = FireworkStyle.PeonyFestive,
                FromBoat = true,
                BoatIndex = 1,
                FiredAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                OriginReal = new FireworkVec3(12f, 4f, -30f),
                Direction = new FireworkVec3(0f, 1f, 0f),
            });
            byte[] showPayload = FireworkProtocol.EncodeShow(new FireworkShowData
            {
                ShowUid = 612u,
                Selection = FireworkSelection.FestiveMix,
                RocketCount = 12,
                FromBoat = true,
                BoatIndex = 1,
                StartedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                OriginReal = new FireworkVec3(15f, 3f, -28f),
                BoatLocalPos = new FireworkVec3(0.4f, 1.0f, 1.5f),
                YawDeg = 45f,
                IntervalSec = 0.85f,
            });

            bridge.SendPacket(CoopModBridge.RouteToBubbleLeader, FireworkProtocol.MsgFireworkLaunched, rocketPayload, reliable: true);
            bridge.SendPacket(CoopModBridge.RouteToBubbleLeader, FireworkProtocol.MsgFireworkShowStarted, showPayload, reliable: true);

            Type rtType = coopAsm.GetType("SailwindCoop.ModApi.ModApiRuntime", throwOnError: true);
            rtType.GetMethod("Tick", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { 0.016f });

            Assert(receivedRocket != null && FireworkProtocol.TryDecodeLaunch(receivedRocket, out FireworkLaunchData decRocket) && decRocket.RocketUid == 512u,
                "Expected bound rocket packet loopback");
            Assert(receivedShow != null && FireworkProtocol.TryDecodeShow(receivedShow, out FireworkShowData decShow) && decShow.ShowUid == 612u,
                "Expected bound show packet loopback");

            // Bridge keybind registration against live SailwindCoop.dll (ABI 1+)
            Assert(CoopModBridge.BridgeApiVersion >= 1 && CoopModBridge.HasBridgeV3,
                "Expected SailwindCoop BridgeApiVersion >= 1 and HasBridgeV3 == true, got ver=" + CoopModBridge.BridgeApiVersion + ", hasV3=" + CoopModBridge.HasBridgeV3);
            UnityEngine.KeyCode kLaunch = UnityEngine.KeyCode.U;
            UnityEngine.KeyCode kShow = UnityEngine.KeyCode.J;
            UnityEngine.KeyCode kCycle = UnityEngine.KeyCode.Y;
            Assert(bridge.RegisterKeybind("fire_rocket", "Firework: Launch", UnityEngine.KeyCode.U, true, () => kLaunch, k => kLaunch = k),
                "RegisterKeybind fire_rocket failed");
            Assert(bridge.RegisterKeybind("fire_show", "Firework: Mortar show", UnityEngine.KeyCode.J, true, () => kShow, k => kShow = k),
                "RegisterKeybind fire_show failed");
            Assert(bridge.RegisterKeybind("cycle_style", "Firework: Cycle style", UnityEngine.KeyCode.Y, true, () => kCycle, k => kCycle = k),
                "RegisterKeybind cycle_style failed");
            kShow = UnityEngine.KeyCode.K;
            bridge.NotifyKeybindChanged();
            Type kbType = coopAsm.GetType("SailwindCoop.Runtime.CoopKeybinds", throwOnError: true);
            kbType.GetMethod("ResetModToDefaults", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { false });
            Assert(kShow == UnityEngine.KeyCode.J, "Expected ResetModToDefaults to restore FireShowKey to J");
            Assert(bridge.UnregisterKeybind("fire_rocket") && bridge.UnregisterKeybind("fire_show") && bridge.UnregisterKeybind("cycle_style"),
                "Expected UnregisterKeybind cleanup to succeed");
        }

        private static void TestEmbeddedRealAudioAndWavDecoder()
        {
            // Verify malformed inputs are cleanly rejected
            Assert(!WavDecoder.TryDecode((byte[])null, out _, out _, out _, out _), "Null WAV must fail");
            Assert(!WavDecoder.TryDecode(new byte[16], out _, out _, out _, out _), "Short WAV must fail");
            byte[] badHeader = new byte[64];
            Encoding.ASCII.GetBytes("NOPE").CopyTo(badHeader, 0);
            Assert(!WavDecoder.TryDecode(badHeader, out _, out _, out _, out _), "Invalid FourCC must fail");

            Assembly modAsm = typeof(WavDecoder).Assembly;
            string[] expected = FireworkAudio.AllEmbeddedAudioResources;
            Assert(expected.Length == 9, "Expected 9 embedded hybrid CC0 audio clips");

            for (int i = 0; i < expected.Length; i++)
            {
                string resName = expected[i];
                using (Stream stream = modAsm.GetManifestResourceStream(resName))
                {
                    Assert(stream != null, "Missing embedded audio resource: " + resName);
                    Assert(WavDecoder.TryDecode(stream, out float[] samples, out int channels, out int sampleRate, out string err),
                        "Failed to decode " + resName + ": " + err);
                    Assert(channels == 1, "Expected mono WAV for " + resName + ", got " + channels);
                    Assert(sampleRate == 44100, "Expected 44100 Hz WAV for " + resName + ", got " + sampleRate);
                    float durationSec = samples.Length / (float)(sampleRate * channels);
                    Assert(durationSec >= 0.50f && durationSec <= 5.0f,
                        "Unexpected duration " + durationSec + "s for " + resName);

                    float peak = 0f;
                    for (int s = 0; s < samples.Length; s++)
                    {
                        float v = samples[s];
                        Assert(!float.IsNaN(v) && !float.IsInfinity(v), "Non-finite sample in " + resName);
                        float abs = Math.Abs(v);
                        if (abs > peak) peak = abs;
                    }
                    Assert(peak >= 0.25f && peak <= 1.0f, "Unexpected peak " + peak + " for " + resName);
                }
            }

            // Deterministic alternation check on consecutive UIDs across stages
            for (uint uid = 1u; uid <= 16u; uid++)
            {
                int a = FireworkAudio.PickVariantIndex(uid, 0u, 2);
                int b = FireworkAudio.PickVariantIndex(uid + 1u, 0u, 2);
                Assert(a != b || ((uid ^ (uid + 1u)) & 8u) != 0u,
                    "Expected consecutive rocket UIDs to alternate hybrid variants");
                Assert(FireworkAudio.PickVariantIndex(uid, 0u, 2) != FireworkAudio.PickVariantIndex(uid, 1u, 2),
                    "Expected adjacent stages to mix A/B variants");
            }
        }

        private static bool HasModApiBridgeEntry(string dllPath)
        {
            if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath))
                return false;
            try
            {
                byte[] bytes = File.ReadAllBytes(dllPath);
                byte[] needle = Encoding.ASCII.GetBytes("CoopModApiBridgeEntry");
                for (int i = 0; i <= bytes.Length - needle.Length; i++)
                {
                    bool match = true;
                    for (int j = 0; j < needle.Length; j++)
                    {
                        if (bytes[i + j] != needle[j])
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match) return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static string ResolveGameDir()
        {
            string env = Environment.GetEnvironmentVariable("SAILWIND_DIR");
            if (!string.IsNullOrEmpty(env) && Directory.Exists(env))
                return env;

            foreach (AssemblyMetadataAttribute attr in typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (attr.Key == "GameDir" && !string.IsNullOrEmpty(attr.Value) && Directory.Exists(attr.Value))
                    return attr.Value;
            }

            return @"D:\SteamLibrary\steamapps\common\Sailwind";
        }

        private static string ResolveCoopPluginPath()
        {
            string env = Environment.GetEnvironmentVariable("SAILWINDCOOP_DLL");
            if (!string.IsNullOrEmpty(env))
                return Path.GetFullPath(env);

            string repoRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
            string[] candidates =
            {
                Path.Combine(_gameDir, "BepInEx", "plugins", "SailwindCoop", "SailwindCoop.dll"),
                Path.Combine(_gameDir, "SailwindCoop", "bin", "Full", "SailwindCoop.dll"),
                Path.Combine(_gameDir, "SailwindCoop", "bin", "Debug", "SailwindCoop.dll"),
                Path.Combine(_gameDir, "SailwindCoop", "bin", "Thunderstore", "SailwindCoop.dll"),
                Path.Combine(repoRoot, "..", "SailwindCoop", "bin", "Full", "SailwindCoop.dll"),
                Path.Combine(repoRoot, "..", "SailwindCoop", "bin", "Debug", "SailwindCoop.dll"),
                Path.Combine(repoRoot, "..", "SailwindCoop", "bin", "Thunderstore", "SailwindCoop.dll"),
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (HasModApiBridgeEntry(candidates[i]))
                    return Path.GetFullPath(candidates[i]);
            }
            return "";
        }

        private static void RegisterAssemblyResolver()
        {
            string managedDir = Path.Combine(_gameDir, "Sailwind_Data", "Managed");
            string bepDir = Path.Combine(_gameDir, "BepInEx", "core");
            string coopLibsDir = Path.Combine(_gameDir, "SailwindCoop", "libs");
            AppDomain.CurrentDomain.AssemblyResolve += (s, args) =>
            {
                string dllName = new AssemblyName(args.Name).Name + ".dll";
                string coopDir = !string.IsNullOrEmpty(_coopPluginPath) ? Path.GetDirectoryName(_coopPluginPath) : null;
                string[] dirs = { coopDir, AppDomain.CurrentDomain.BaseDirectory, managedDir, bepDir, coopLibsDir };
                for (int i = 0; i < dirs.Length; i++)
                {
                    if (string.IsNullOrEmpty(dirs[i])) continue;
                    string candidate = Path.Combine(dirs[i], dllName);
                    if (File.Exists(candidate))
                        return Assembly.LoadFrom(candidate);
                }
                return null;
            };
        }
    }
}
