using System;
using System.Reflection;
using SailwindCoop.ModBridge;
using UnityEngine;

namespace SailwindNewYearFireworks.Core
{
    /// <summary>
    /// Handles Sailwind Floating Origin conversions, camera resolution, local player/boat lookups,
    /// external FreeCam detection, and mortar crate placement on decks or shores.
    /// </summary>
    public static class FireworkCoords
    {
        private const string FreeCamGuid = "com.DogEggz.sailwind.freecameraandcollision";
        private const float MinElevationDegrees = 56f;
        private const float MaxElevationDegrees = 86f;
        private const float GazeRangeDegrees = 85f;
        private const float PlayerObserverFootOffsetY = -0.60f;
        private const float MortarForwardDistance = 1.25f;

        private static PlayerEmbarkerNew _cachedEmbarker;
        private static float _embarkerRetryAt;

        private static Camera _cachedCamera;
        private static float _cameraCacheUntil;
        private static Camera[] _cameraScratch = new Camera[8];

        private static bool _freeCamProbed;
        private static Func<bool> _freeCamIsOnGetter;
        private static Func<bool> _photoModeIsOpenGetter;

        public static bool IsOriginReady => FloatingOriginManager.instance != null;

        public static bool IsOriginShifting
        {
            get
            {
                try { return GameState.waitingForShift || FloatingOriginManager.ShiftingThisFrame; }
                catch { return false; }
            }
        }

        public static Vector3 ToReal(Vector3 localPos)
        {
            if (CoopModBridge.IsCoopLoaded)
                return CoopModBridge.ToRealPos(localPos);

            FloatingOriginManager fom = FloatingOriginManager.instance;
            return fom != null ? fom.ShiftingPosToRealPos(localPos) : localPos;
        }

        public static Vector3 ToLocal(Vector3 realPos)
        {
            if (CoopModBridge.IsCoopLoaded)
                return CoopModBridge.ToLocalPos(realPos);

            FloatingOriginManager fom = FloatingOriginManager.instance;
            return fom != null ? fom.RealPosToShiftingPos(realPos) : realPos;
        }

        public static Vector3 ToUnity(FireworkVec3 v)
        {
            return new Vector3(v.X, v.Y, v.Z);
        }

        public static FireworkVec3 FromUnity(Vector3 v)
        {
            return new FireworkVec3(v.x, v.y, v.z);
        }

        public static Camera ResolveActiveCamera(CoopModBridge coop = null)
        {
            if (coop != null && CoopModBridge.HasBridgeV2)
            {
                Camera picked = coop.PickRenderCamera();
                if (picked != null && picked.isActiveAndEnabled && picked.targetTexture == null)
                {
                    _cachedCamera = picked;
                    _cameraCacheUntil = Time.unscaledTime + 0.10f;
                    return picked;
                }
            }

            float now = Time.unscaledTime;
            if (_cachedCamera != null && _cachedCamera.isActiveAndEnabled && _cachedCamera.targetTexture == null && now < _cameraCacheUntil)
                return _cachedCamera;

            _cameraCacheUntil = now + 0.25f;
            Camera main = Camera.main;
            if (main != null && main.isActiveAndEnabled && main.targetTexture == null)
            {
                _cachedCamera = main;
                return main;
            }

            int count = Camera.allCamerasCount;
            if (count > _cameraScratch.Length)
                _cameraScratch = new Camera[count];

            int filled = Camera.GetAllCameras(_cameraScratch);
            Camera best = null;
            for (int i = 0; i < filled; i++)
            {
                Camera c = _cameraScratch[i];
                if (c != null && c.enabled && c.isActiveAndEnabled && c.targetTexture == null && (best == null || c.depth > best.depth))
                    best = c;
            }
            _cachedCamera = best;
            return best;
        }

        public static Transform ResolveLocalPlayerBody(CoopModBridge coop)
        {
            if (coop != null)
            {
                Transform bridgeBody = coop.GetLocalPlayerRenderBody();
                if (bridgeBody != null)
                    return bridgeBody;
            }

            if (_cachedEmbarker == null && Time.unscaledTime >= _embarkerRetryAt)
            {
                _embarkerRetryAt = Time.unscaledTime + 0.5f;
                _cachedEmbarker = UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
            }

            if (_cachedEmbarker != null && _cachedEmbarker.playerObserver != null)
                return _cachedEmbarker.playerObserver;

            if (Refs.observerMirror != null)
                return Refs.observerMirror.transform;

            return null;
        }

        public static Transform ResolveLocalBoat(CoopModBridge coop)
        {
            if (coop != null && CoopModBridge.HasBridgeV2)
            {
                Transform bridgeBoat = coop.GetLocalBoat();
                if (bridgeBoat != null)
                    return bridgeBoat;
            }

            if (GameState.currentBoat != null)
                return GameState.currentBoat;

            if (_cachedEmbarker == null && Time.unscaledTime >= _embarkerRetryAt)
            {
                _cachedEmbarker = UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
                _embarkerRetryAt = Time.unscaledTime + 0.5f;
            }

            if (_cachedEmbarker != null && _cachedEmbarker.debugOutCurrentBoat != null)
                return _cachedEmbarker.debugOutCurrentBoat;

            return null;
        }

        public static bool TryToBoatWorldPose(
            CoopModBridge coop,
            bool fromBoat,
            ushort boatIndex,
            Vector3 boatLocalPos,
            float boatLocalYawDeg,
            out Vector3 worldPos,
            out Quaternion worldRot)
        {
            Quaternion localRot = Quaternion.Euler(0f, boatLocalYawDeg, 0f);
            if (!fromBoat)
            {
                worldPos = boatLocalPos;
                worldRot = localRot;
                return false;
            }

            if (coop != null && boatIndex != FireworkProtocol.NoBoatIndex && coop.TryGetBoatBody(boatIndex, out _))
            {
                if (coop.TryToBoatWorld(boatIndex, boatLocalPos, localRot, out worldPos, out worldRot))
                    return true;
            }

            // Solo fallback when SailwindCoop is not installed or offline
            if (!CoopModBridge.IsInSession)
            {
                Transform soloBoat = ResolveLocalBoat(coop);
                if (soloBoat != null)
                {
                    worldPos = soloBoat.TransformPoint(boatLocalPos);
                    worldRot = soloBoat.rotation * localRot;
                    return true;
                }
            }

            worldPos = boatLocalPos;
            worldRot = localRot;
            return false;
        }

        public static bool IsExternalFreeCamActive()
        {
            EnsureFreeCamProbed();
            if (_freeCamIsOnGetter != null)
            {
                try
                {
                    if (_freeCamIsOnGetter()) return true;
                }
                catch { }
            }
            if (_photoModeIsOpenGetter != null)
            {
                try
                {
                    if (_photoModeIsOpenGetter()) return true;
                }
                catch { }
            }
            return false;
        }

        public static void ComputeLaunchOriginAndDirection(
            CoopModBridge coop,
            Transform playerBody,
            out Vector3 worldOrigin,
            out Vector3 worldDir,
            out bool fromBoat,
            out ushort boatIndex)
        {
            ResolveLookHorizAndPitch(coop, playerBody, out bool detached, out Camera cam, out Vector3 horiz, out float rawPitchDeg);

            float pitchDeg;
            if (rawPitchDeg <= 0f)
                pitchDeg = MinElevationDegrees;
            else if (rawPitchDeg >= GazeRangeDegrees)
                pitchDeg = MaxElevationDegrees;
            else
                pitchDeg = Mathf.Lerp(MinElevationDegrees, MaxElevationDegrees, rawPitchDeg / GazeRangeDegrees);

            float pitchRad = pitchDeg * Mathf.Deg2Rad;
            worldDir = (horiz * Mathf.Cos(pitchRad) + Vector3.up * Mathf.Sin(pitchRad)).normalized;

            if (!detached && cam != null)
                worldOrigin = cam.transform.position + Vector3.up * 0.14f + horiz * 0.45f;
            else
                worldOrigin = playerBody.position + Vector3.up * 0.95f + horiz * 0.42f;

            ResolveBoatAttachment(coop, playerBody, out fromBoat, out boatIndex, out _, out _);
        }

        public static void ComputeMortarPlacement(
            CoopModBridge coop,
            Transform playerBody,
            out Vector3 worldOrigin,
            out float yawDeg,
            out bool fromBoat,
            out ushort boatIndex,
            out Vector3 boatLocalPos)
        {
            ResolveLookHorizAndPitch(coop, playerBody, out _, out _, out Vector3 horiz, out _);

            Vector3 feetPos = playerBody.position + Vector3.up * PlayerObserverFootOffsetY;
            worldOrigin = feetPos + horiz * MortarForwardDistance;

            ResolveBoatAttachment(coop, playerBody, out fromBoat, out boatIndex, out Transform localBoatTransform, out bool resolvedViaCoop);
            if (!fromBoat && worldOrigin.y < 0.08f)
                worldOrigin.y = 0.08f;

            float worldYawDeg = Mathf.Atan2(horiz.x, horiz.z) * Mathf.Rad2Deg;
            Quaternion worldRot = Quaternion.Euler(0f, worldYawDeg, 0f);

            if (fromBoat && resolvedViaCoop && coop != null && boatIndex != FireworkProtocol.NoBoatIndex)
            {
                coop.ToBoatLocal(boatIndex, worldOrigin, worldRot, out boatLocalPos, out Quaternion localRot);
                yawDeg = localRot.eulerAngles.y;
            }
            else if (fromBoat && localBoatTransform != null)
            {
                boatLocalPos = localBoatTransform.InverseTransformPoint(worldOrigin);
                Quaternion localRot = Quaternion.Inverse(localBoatTransform.rotation) * worldRot;
                yawDeg = localRot.eulerAngles.y;
            }
            else
            {
                fromBoat = false;
                boatIndex = FireworkProtocol.NoBoatIndex;
                boatLocalPos = Vector3.zero;
                yawDeg = worldYawDeg;
            }
        }

        public static void SampleCurrentWind(out float windX, out float windZ)
        {
            windX = 0f;
            windZ = 0f;
            try
            {
                Vector3 w = global::Wind.currentWind;
                if (!float.IsNaN(w.x) && !float.IsInfinity(w.x))
                    windX = w.x;
                if (!float.IsNaN(w.z) && !float.IsInfinity(w.z))
                    windZ = w.z;
            }
            catch
            {
                windX = 0f;
                windZ = 0f;
            }
        }

        private static void ResolveBoatAttachment(
            CoopModBridge coop,
            Transform playerBody,
            out bool fromBoat,
            out ushort boatIndex,
            out Transform soloBoatTransform,
            out bool resolvedViaCoop)
        {
            fromBoat = false;
            boatIndex = FireworkProtocol.NoBoatIndex;
            soloBoatTransform = ResolveLocalBoat(coop);
            resolvedViaCoop = false;

            if (coop != null)
            {
                if (soloBoatTransform != null &&
                    coop.TryGetBoatIndex(soloBoatTransform, out boatIndex) &&
                    coop.TryGetBoatBody(boatIndex, out _))
                {
                    fromBoat = true;
                    resolvedViaCoop = true;
                    return;
                }
                if (coop.TryGetBoatIndex(playerBody, out boatIndex) &&
                    coop.TryGetBoatBody(boatIndex, out _))
                {
                    fromBoat = true;
                    resolvedViaCoop = true;
                    return;
                }
                boatIndex = FireworkProtocol.NoBoatIndex;
            }

            if (!CoopModBridge.IsInSession && soloBoatTransform != null)
            {
                fromBoat = true;
                boatIndex = 0;
            }
        }

        private static void ResolveLookHorizAndPitch(
            CoopModBridge coop,
            Transform playerBody,
            out bool detached,
            out Camera cam,
            out Vector3 horiz,
            out float rawPitchDeg)
        {
            bool thirdPerson = false;
            try
            {
                thirdPerson = BoatCamera.on;
            }
            catch
            {
                thirdPerson = false;
            }

            cam = ResolveActiveCamera(coop);
            detached = thirdPerson ||
                       IsExternalFreeCamActive() ||
                       cam == null ||
                       (cam.transform.position - playerBody.position).sqrMagnitude > 6.25f;

            Vector3 look = !detached && cam != null ? cam.transform.forward : playerBody.forward;
            horiz = new Vector3(look.x, 0f, look.z);
            if (horiz.sqrMagnitude < 1e-4f)
            {
                Vector3 bodyFwd = playerBody.forward;
                horiz = new Vector3(bodyFwd.x, 0f, bodyFwd.z);
                if (horiz.sqrMagnitude < 1e-4f)
                    horiz = Vector3.forward;
            }
            horiz.Normalize();
            rawPitchDeg = Mathf.Asin(Mathf.Clamp(look.y, -1f, 1f)) * Mathf.Rad2Deg;
        }

        private static void EnsureFreeCamProbed()
        {
            if (_freeCamProbed) return;
            _freeCamProbed = true;

            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(FreeCamGuid, out BepInEx.PluginInfo info) || info == null)
                    return;

                Assembly asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                if (asm == null)
                {
                    Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                    for (int i = 0; i < loaded.Length; i++)
                    {
                        if (string.Equals(loaded[i].GetName().Name, "FreeCameraAndCollision", StringComparison.Ordinal))
                        {
                            asm = loaded[i];
                            break;
                        }
                    }
                }
                if (asm == null) return;

                Type photoType = asm.GetType("FreeCameraAndCollision.PhotoMode");
                Type camType = asm.GetType("FreeCameraAndCollision.FreeCameraController");
                _photoModeIsOpenGetter = BindStaticBoolGetter(photoType != null ? photoType.GetProperty("IsOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null);
                _freeCamIsOnGetter = BindStaticBoolGetter(camType != null ? camType.GetProperty("IsFreeCameraOn", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null);
            }
            catch
            {
            }
        }

        private static Func<bool> BindStaticBoolGetter(PropertyInfo prop)
        {
            if (prop == null || prop.PropertyType != typeof(bool))
                return null;

            MethodInfo getter = prop.GetGetMethod(true);
            if (getter == null || !getter.IsStatic)
                return null;

            try
            {
                return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter, throwOnBindFailure: false);
            }
            catch
            {
                return null;
            }
        }
    }
}
