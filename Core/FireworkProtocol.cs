using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindNewYearFireworks.Core
{
    public readonly struct FireworkVec3
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public FireworkVec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public float SqrMagnitude => X * X + Y * Y + Z * Z;
    }

    public struct FireworkLaunchData
    {
        public uint RocketUid;
        public FireworkStyle Style;
        public bool FromBoat;
        public ushort BoatIndex;
        public long FiredAtUtcMs;
        public FireworkVec3 OriginReal;
        public FireworkVec3 Direction;
        public float WindX;
        public float WindZ;
    }

    public struct FireworkShowData
    {
        public uint ShowUid;
        public FireworkSelection Selection;
        public byte RocketCount;
        public bool FromBoat;
        public ushort BoatIndex;
        public long StartedAtUtcMs;
        public FireworkVec3 OriginReal;
        public FireworkVec3 BoatLocalPos;
        public float YawDeg;
        public float WindX;
        public float WindZ;
        public float IntervalSec;
    }

    public enum FireworkActiveEventKind : byte
    {
        None = 0,
        Rocket = 1,
        Show = 2,
    }

    /// <summary>
    /// Wire payloads, state-store codecs, deduplicator, and deterministic mortar show choreography.
    /// Pure .NET types only so headless smoke tests execute without Unity Engine ECalls.
    /// </summary>
    public static class FireworkProtocol
    {
        public const ushort SchemaVersion = 1;
        public const byte PayloadFormatVersion = 1;

        public const ushort MsgFireworkLaunched = 1;
        public const ushort MsgFireworkShowStarted = 2;

        public const ushort KeyPreferredStyle = 1;
        public const ushort KeyLastActiveEvent = 2;

        public const int PreferredStyleBytes = 2;
        public static bool TryDecodeBaseline(byte[] value, out EffectRunStamp stamp, out FireworkActiveEventKind kind, out FireworkLaunchData launch, out FireworkShowData show)
        {
            kind = default; launch = default; show = default;
            if (!EffectRunStamp.TryUnwrap(value, out stamp, out byte[] payload) ||
                !TryDecodeActiveEvent(payload, out kind, out launch, out show)) return false;
            if (kind == FireworkActiveEventKind.Show) show = SanitizeShow(show);
            else launch = SanitizeLaunch(launch);
            return true;
        }

        public const int LaunchPayloadBytes = 49;
        public const int ShowPayloadBytes = 58;
        public const int ActiveRocketEventBytes = 1 + LaunchPayloadBytes;
        public const int ActiveShowEventBytes = 1 + ShowPayloadBytes;

        public const float MaxCoordinateMagnitude = 1e7f;
        public const float MinOriginY = -200f;
        public const float MaxOriginY = 4000f;
        public const float MaxBoatLocalMagnitude = 500f;
        public const float MaxWindComponent = 45f;
        public const float MinLaunchDirY = 0.35f;
        public const float MinDecodedDirY = 0.34f;
        public const byte MinShowRockets = 3;
        public const byte MaxShowRockets = 24;
        public const float MinShowIntervalSec = 0.20f;
        public const float MaxShowIntervalSec = 3.00f;
        public const ushort NoBoatIndex = ushort.MaxValue;

        private const byte FlagFromBoat = 1;

        public static byte[] EncodePreferredStyle(FireworkSelection selection)
        {
            return new[]
            {
                PayloadFormatVersion,
                (byte)FireworkPalette.SanitizeSelection(selection),
            };
        }

        public static bool TryDecodePreferredStyle(byte[] raw, out FireworkSelection selection)
        {
            selection = FireworkSelection.FestiveMix;
            if (raw == null || raw.Length != PreferredStyleBytes)
                return false;
            if (raw[0] != PayloadFormatVersion || !FireworkPalette.IsValidSelection(raw[1]))
                return false;

            selection = (FireworkSelection)raw[1];
            return true;
        }

        public static FireworkLaunchData SanitizeLaunch(in FireworkLaunchData data)
        {
            bool fromBoat = data.FromBoat && data.BoatIndex != NoBoatIndex;
            ushort boatIndex = fromBoat ? data.BoatIndex : NoBoatIndex;

            return new FireworkLaunchData
            {
                RocketUid = data.RocketUid,
                Style = FireworkPalette.SanitizeStyle(data.Style),
                FromBoat = fromBoat,
                BoatIndex = boatIndex,
                FiredAtUtcMs = data.FiredAtUtcMs > 0L ? data.FiredAtUtcMs : 0L,
                OriginReal = new FireworkVec3(
                    ClampFinite(data.OriginReal.X, -MaxCoordinateMagnitude, MaxCoordinateMagnitude),
                    ClampFinite(data.OriginReal.Y, MinOriginY, MaxOriginY),
                    ClampFinite(data.OriginReal.Z, -MaxCoordinateMagnitude, MaxCoordinateMagnitude)),
                Direction = NormalizeDirectionForLaunch(data.Direction),
                WindX = ClampFinite(data.WindX, -MaxWindComponent, MaxWindComponent),
                WindZ = ClampFinite(data.WindZ, -MaxWindComponent, MaxWindComponent),
            };
        }

        public static byte[] EncodeLaunch(in FireworkLaunchData data)
        {
            if (data.RocketUid == 0u)
                throw new ArgumentOutOfRangeException("RocketUid", "RocketUid must be non-zero.");

            FireworkLaunchData safe = SanitizeLaunch(data);

            byte[] buffer = new byte[LaunchPayloadBytes];
            using (var ms = new MemoryStream(buffer, writable: true))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(PayloadFormatVersion);
                bw.Write(safe.RocketUid);
                bw.Write((byte)safe.Style);
                bw.Write(safe.FromBoat ? FlagFromBoat : (byte)0);
                bw.Write(safe.BoatIndex);
                bw.Write(safe.FiredAtUtcMs);
                bw.Write(safe.OriginReal.X);
                bw.Write(safe.OriginReal.Y);
                bw.Write(safe.OriginReal.Z);
                bw.Write(safe.Direction.X);
                bw.Write(safe.Direction.Y);
                bw.Write(safe.Direction.Z);
                bw.Write(safe.WindX);
                bw.Write(safe.WindZ);
            }
            return buffer;
        }

        public static bool TryDecodeLaunch(byte[] raw, out FireworkLaunchData data)
        {
            data = default(FireworkLaunchData);
            if (raw == null || raw.Length != LaunchPayloadBytes)
                return false;

            try
            {
                using (var ms = new MemoryStream(raw, writable: false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false))
                {
                    return TryReadLaunchFromReader(br, out data);
                }
            }
            catch
            {
                data = default(FireworkLaunchData);
                return false;
            }
        }

        public static FireworkShowData SanitizeShow(in FireworkShowData data)
        {
            bool fromBoat = data.FromBoat && data.BoatIndex != NoBoatIndex;
            ushort boatIndex = fromBoat ? data.BoatIndex : NoBoatIndex;

            byte count = data.RocketCount;
            if (count < MinShowRockets) count = MinShowRockets;
            if (count > MaxShowRockets) count = MaxShowRockets;

            return new FireworkShowData
            {
                ShowUid = data.ShowUid,
                Selection = FireworkPalette.SanitizeSelection(data.Selection),
                RocketCount = count,
                FromBoat = fromBoat,
                BoatIndex = boatIndex,
                StartedAtUtcMs = data.StartedAtUtcMs > 0L ? data.StartedAtUtcMs : 0L,
                OriginReal = new FireworkVec3(
                    ClampFinite(data.OriginReal.X, -MaxCoordinateMagnitude, MaxCoordinateMagnitude),
                    ClampFinite(data.OriginReal.Y, MinOriginY, MaxOriginY),
                    ClampFinite(data.OriginReal.Z, -MaxCoordinateMagnitude, MaxCoordinateMagnitude)),
                BoatLocalPos = fromBoat
                    ? new FireworkVec3(
                        ClampFinite(data.BoatLocalPos.X, -MaxBoatLocalMagnitude, MaxBoatLocalMagnitude),
                        ClampFinite(data.BoatLocalPos.Y, -MaxBoatLocalMagnitude, MaxBoatLocalMagnitude),
                        ClampFinite(data.BoatLocalPos.Z, -MaxBoatLocalMagnitude, MaxBoatLocalMagnitude))
                    : new FireworkVec3(0f, 0f, 0f),
                YawDeg = NormalizeYawDegrees(data.YawDeg),
                WindX = ClampFinite(data.WindX, -MaxWindComponent, MaxWindComponent),
                WindZ = ClampFinite(data.WindZ, -MaxWindComponent, MaxWindComponent),
                IntervalSec = ClampFinite(data.IntervalSec, MinShowIntervalSec, MaxShowIntervalSec),
            };
        }

        public static byte[] EncodeShow(in FireworkShowData data)
        {
            if (data.ShowUid == 0u)
                throw new ArgumentOutOfRangeException("ShowUid", "ShowUid must be non-zero.");

            FireworkShowData safe = SanitizeShow(data);

            byte[] buffer = new byte[ShowPayloadBytes];
            using (var ms = new MemoryStream(buffer, writable: true))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(PayloadFormatVersion);
                bw.Write(safe.ShowUid);
                bw.Write((byte)safe.Selection);
                bw.Write(safe.RocketCount);
                bw.Write(safe.FromBoat ? FlagFromBoat : (byte)0);
                bw.Write(safe.BoatIndex);
                bw.Write(safe.StartedAtUtcMs);
                bw.Write(safe.OriginReal.X);
                bw.Write(safe.OriginReal.Y);
                bw.Write(safe.OriginReal.Z);
                bw.Write(safe.BoatLocalPos.X);
                bw.Write(safe.BoatLocalPos.Y);
                bw.Write(safe.BoatLocalPos.Z);
                bw.Write(safe.YawDeg);
                bw.Write(safe.WindX);
                bw.Write(safe.WindZ);
                bw.Write(safe.IntervalSec);
            }
            return buffer;
        }

        public static bool TryDecodeShow(byte[] raw, out FireworkShowData data)
        {
            data = default(FireworkShowData);
            if (raw == null || raw.Length != ShowPayloadBytes)
                return false;

            try
            {
                using (var ms = new MemoryStream(raw, writable: false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false))
                {
                    return TryReadShowFromReader(br, out data);
                }
            }
            catch
            {
                data = default(FireworkShowData);
                return false;
            }
        }

        public static byte[] EncodeActiveRocketEvent(in FireworkLaunchData data)
        {
            byte[] payload = EncodeLaunch(data);
            byte[] wrapped = new byte[ActiveRocketEventBytes];
            wrapped[0] = (byte)FireworkActiveEventKind.Rocket;
            Buffer.BlockCopy(payload, 0, wrapped, 1, LaunchPayloadBytes);
            return wrapped;
        }

        public static byte[] EncodeActiveShowEvent(in FireworkShowData data)
        {
            byte[] payload = EncodeShow(data);
            byte[] wrapped = new byte[ActiveShowEventBytes];
            wrapped[0] = (byte)FireworkActiveEventKind.Show;
            Buffer.BlockCopy(payload, 0, wrapped, 1, ShowPayloadBytes);
            return wrapped;
        }

        public static bool TryDecodeActiveEvent(
            byte[] raw,
            out FireworkActiveEventKind kind,
            out FireworkLaunchData launch,
            out FireworkShowData show)
        {
            kind = FireworkActiveEventKind.None;
            launch = default(FireworkLaunchData);
            show = default(FireworkShowData);

            if (raw == null || raw.Length < 2)
                return false;

            if (raw[0] == (byte)FireworkActiveEventKind.Rocket && raw.Length == ActiveRocketEventBytes)
            {
                try
                {
                    using (var ms = new MemoryStream(raw, 1, LaunchPayloadBytes, writable: false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false))
                    {
                        if (!TryReadLaunchFromReader(br, out launch))
                            return false;
                        kind = FireworkActiveEventKind.Rocket;
                        return true;
                    }
                }
                catch
                {
                    return false;
                }
            }

            if (raw[0] == (byte)FireworkActiveEventKind.Show && raw.Length == ActiveShowEventBytes)
            {
                try
                {
                    using (var ms = new MemoryStream(raw, 1, ShowPayloadBytes, writable: false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false))
                    {
                        if (!TryReadShowFromReader(br, out show))
                            return false;
                        kind = FireworkActiveEventKind.Show;
                        return true;
                    }
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }

        private static bool TryReadLaunchFromReader(BinaryReader br, out FireworkLaunchData data)
        {
            data = default(FireworkLaunchData);
            byte ver = br.ReadByte();
            if (ver != PayloadFormatVersion)
                return false;

            uint rocketUid = br.ReadUInt32();
            byte rawStyle = br.ReadByte();
            byte flags = br.ReadByte();
            ushort boatIndex = br.ReadUInt16();
            long firedAt = br.ReadInt64();
            float ox = br.ReadSingle();
            float oy = br.ReadSingle();
            float oz = br.ReadSingle();
            float dx = br.ReadSingle();
            float dy = br.ReadSingle();
            float dz = br.ReadSingle();
            float wx = br.ReadSingle();
            float wz = br.ReadSingle();

            if (rocketUid == 0u || !FireworkPalette.IsValidStyle(rawStyle) || (flags & ~FlagFromBoat) != 0 || firedAt < 0L)
                return false;

            bool fromBoat = (flags & FlagFromBoat) != 0;
            if ((fromBoat && boatIndex == NoBoatIndex) || (!fromBoat && boatIndex != NoBoatIndex))
                return false;

            if (!IsValidHorizCoord(ox) || !IsValidOriginY(oy) || !IsValidHorizCoord(oz))
                return false;

            if (!IsFinite(dx) || !IsFinite(dy) || !IsFinite(dz) || !IsFinite(wx) || !IsFinite(wz))
                return false;

            double dirLenSq = (double)dx * dx + (double)dy * dy + (double)dz * dz;
            if (double.IsNaN(dirLenSq) || double.IsInfinity(dirLenSq) || dirLenSq < 0.25 || dirLenSq > 4.0)
                return false;

            double invLen = 1.0 / Math.Sqrt(dirLenSq);
            float nx = (float)(dx * invLen);
            float ny = (float)(dy * invLen);
            float nz = (float)(dz * invLen);

            if (!IsFinite(nx) || !IsFinite(ny) || !IsFinite(nz) || ny < MinDecodedDirY)
                return false;

            data = new FireworkLaunchData
            {
                RocketUid = rocketUid,
                Style = (FireworkStyle)rawStyle,
                FromBoat = fromBoat,
                BoatIndex = boatIndex,
                FiredAtUtcMs = firedAt,
                OriginReal = new FireworkVec3(ox, oy, oz),
                Direction = new FireworkVec3(nx, ny, nz),
                WindX = ClampFinite(wx, -MaxWindComponent, MaxWindComponent),
                WindZ = ClampFinite(wz, -MaxWindComponent, MaxWindComponent),
            };
            return true;
        }

        private static bool TryReadShowFromReader(BinaryReader br, out FireworkShowData data)
        {
            data = default(FireworkShowData);
            byte ver = br.ReadByte();
            if (ver != PayloadFormatVersion)
                return false;

            uint showUid = br.ReadUInt32();
            byte rawSel = br.ReadByte();
            byte rocketCount = br.ReadByte();
            byte flags = br.ReadByte();
            ushort boatIndex = br.ReadUInt16();
            long startedAt = br.ReadInt64();
            float ox = br.ReadSingle();
            float oy = br.ReadSingle();
            float oz = br.ReadSingle();
            float bx = br.ReadSingle();
            float by = br.ReadSingle();
            float bz = br.ReadSingle();
            float yawDeg = br.ReadSingle();
            float wx = br.ReadSingle();
            float wz = br.ReadSingle();
            float intervalSec = br.ReadSingle();

            if (showUid == 0u ||
                !FireworkPalette.IsValidSelection(rawSel) ||
                rocketCount < MinShowRockets ||
                rocketCount > MaxShowRockets ||
                (flags & ~FlagFromBoat) != 0 ||
                startedAt < 0L)
            {
                return false;
            }

            bool fromBoat = (flags & FlagFromBoat) != 0;
            if ((fromBoat && boatIndex == NoBoatIndex) || (!fromBoat && boatIndex != NoBoatIndex))
                return false;

            if (!IsValidHorizCoord(ox) || !IsValidOriginY(oy) || !IsValidHorizCoord(oz))
                return false;

            if (!IsFinite(bx) || !IsFinite(by) || !IsFinite(bz) ||
                Math.Abs(bx) > MaxBoatLocalMagnitude || Math.Abs(by) > MaxBoatLocalMagnitude || Math.Abs(bz) > MaxBoatLocalMagnitude)
                return false;

            if (!fromBoat && (bx != 0f || by != 0f || bz != 0f))
                return false;

            if (!IsFinite(yawDeg) || Math.Abs(yawDeg) > 720f || !IsFinite(wx) || !IsFinite(wz))
                return false;

            if (!IsFinite(intervalSec) || intervalSec < MinShowIntervalSec || intervalSec > MaxShowIntervalSec)
                return false;

            data = new FireworkShowData
            {
                ShowUid = showUid,
                Selection = (FireworkSelection)rawSel,
                RocketCount = rocketCount,
                FromBoat = fromBoat,
                BoatIndex = boatIndex,
                StartedAtUtcMs = startedAt,
                OriginReal = new FireworkVec3(ox, oy, oz),
                BoatLocalPos = fromBoat ? new FireworkVec3(bx, by, bz) : new FireworkVec3(0f, 0f, 0f),
                YawDeg = NormalizeYawDegrees(yawDeg),
                WindX = ClampFinite(wx, -MaxWindComponent, MaxWindComponent),
                WindZ = ClampFinite(wz, -MaxWindComponent, MaxWindComponent),
                IntervalSec = intervalSec,
            };
            return true;
        }

        private static FireworkVec3 NormalizeDirectionForLaunch(FireworkVec3 dir)
        {
            if (!IsFinite(dir.X) || !IsFinite(dir.Y) || !IsFinite(dir.Z))
                return new FireworkVec3(0f, 1f, 0f);

            double lenSq = (double)dir.X * dir.X + (double)dir.Y * dir.Y + (double)dir.Z * dir.Z;
            if (lenSq < 1e-6 || double.IsNaN(lenSq) || double.IsInfinity(lenSq))
                return new FireworkVec3(0f, 1f, 0f);

            double invLen = 1.0 / Math.Sqrt(lenSq);
            double nx = dir.X * invLen;
            double ny = dir.Y * invLen;
            double nz = dir.Z * invLen;

            if (ny < MinLaunchDirY)
            {
                double horizLenSq = nx * nx + nz * nz;
                double targetHoriz = Math.Sqrt(1.0 - (double)MinLaunchDirY * MinLaunchDirY);
                if (horizLenSq < 1e-6)
                    return new FireworkVec3(0f, 1f, 0f);
                double horizScale = targetHoriz / Math.Sqrt(horizLenSq);
                nx *= horizScale;
                ny = MinLaunchDirY;
                nz *= horizScale;
            }
            return new FireworkVec3((float)nx, (float)ny, (float)nz);
        }

        private static float NormalizeYawDegrees(float yaw)
        {
            if (!IsFinite(yaw)) return 0f;
            float wrapped = yaw % 360f;
            if (wrapped < 0f) wrapped += 360f;
            return wrapped;
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static bool IsValidHorizCoord(float v) => IsFinite(v) && Math.Abs(v) <= MaxCoordinateMagnitude;

        private static bool IsValidOriginY(float v) => IsFinite(v) && v >= MinOriginY && v <= MaxOriginY;

        private static float ClampFinite(float v, float min, float max)
        {
            if (!IsFinite(v)) return 0f;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }

    public sealed class FireworkDeduplicator
    {
        public const int DefaultCapacity = 256;

        private readonly int _capacity;
        private readonly Queue<uint> _order = new Queue<uint>();
        private readonly HashSet<uint> _seen = new HashSet<uint>();

        public FireworkDeduplicator(int capacity = DefaultCapacity)
        {
            _capacity = capacity > 0 ? capacity : DefaultCapacity;
        }

        public bool Contains(uint uid)
        {
            return uid != 0u && _seen.Contains(uid);
        }

        public bool TryMarkSeen(uint uid)
        {
            if (uid == 0u || !_seen.Add(uid))
                return false;

            _order.Enqueue(uid);
            while (_order.Count > _capacity)
            {
                uint evicted = _order.Dequeue();
                _seen.Remove(evicted);
            }
            return true;
        }

        public void Clear()
        {
            _order.Clear();
            _seen.Clear();
        }
    }

    /// <summary>
    /// Deterministic timing, tube mapping, fan spread, and style progression for a 3x3 Mortar Battery show.
    /// Pure C#.
    /// </summary>
    public static class FireworkShowChoreographer
    {
        public const float FuseDurationSeconds = 1.80f;
        public const byte DefaultRocketCount = 12;
        public const float DefaultIntervalSeconds = 0.85f;
        public const float PostShowCrateLingeringSeconds = 1.00f;

        private static readonly FireworkStyle[] MixSequence =
        {
            FireworkStyle.ChrysanthemumGold,
            FireworkStyle.PeonyFestive,
            FireworkStyle.WillowSilver,
            FireworkStyle.FrostStar,
            FireworkStyle.CrackleRainbow,
        };

        public static uint ChildRocketUid(uint showUid, int index)
        {
            unchecked
            {
                uint h = showUid ^ (((uint)(index + 1)) * 0x9E3779B9u);
                h ^= h >> 16;
                h *= 0x85EBCA6Bu;
                h ^= h >> 13;
                return h == 0u ? (uint)(index + 1) : h;
            }
        }

        public static float GetRocketFireOffsetSeconds(int index, int rocketCount, float intervalSec)
        {
            float clampedInterval = intervalSec < FireworkProtocol.MinShowIntervalSec
                ? FireworkProtocol.MinShowIntervalSec
                : (intervalSec > FireworkProtocol.MaxShowIntervalSec ? FireworkProtocol.MaxShowIntervalSec : intervalSec);

            if (rocketCount >= 6)
            {
                int finaleStart = rocketCount - 3;
                if (index >= finaleStart)
                {
                    float baseAtFinale = FuseDurationSeconds + finaleStart * clampedInterval;
                    int step = index - finaleStart;
                    return baseAtFinale + step * (clampedInterval * 0.34f);
                }
            }

            return FuseDurationSeconds + index * clampedInterval;
        }

        public static FireworkStyle ResolveShowRocketStyle(FireworkSelection selection, uint showUid, int index, int rocketCount)
        {
            FireworkSelection safe = FireworkPalette.SanitizeSelection(selection);
            if (safe != FireworkSelection.FestiveMix)
                return (FireworkStyle)(byte)safe;

            if (index >= rocketCount - 1)
                return FireworkStyle.GrandFinale;
            if (rocketCount >= 8 && index == rocketCount - 2)
                return FireworkStyle.GrandFinale;

            int offset = (int)(showUid % (uint)MixSequence.Length);
            return MixSequence[(index + offset) % MixSequence.Length];
        }

        public static void GetRocketSpec(
            in FireworkShowData show,
            int index,
            out uint childUid,
            out FireworkStyle style,
            out float fireOffsetSeconds,
            out float yawOffsetDeg,
            out float pitchDeg,
            out FireworkVec3 localMuzzleOffset)
        {
            int count = show.RocketCount;
            if (index < 0) index = 0;
            if (index >= count) index = count - 1;

            childUid = ChildRocketUid(show.ShowUid, index);
            style = ResolveShowRocketStyle(show.Selection, show.ShowUid, index, count);
            fireOffsetSeconds = GetRocketFireOffsetSeconds(index, count, show.IntervalSec);

            int tube = index % 9;
            int col = (tube % 3) - 1; // -1, 0, +1 across X
            int row = (tube / 3) - 1; // -1, 0, +1 across Z

            localMuzzleOffset = new FireworkVec3(col * 0.115f, 0.34f, row * 0.115f);

            // Alternating fan sweeps across the 3x3 mortar tubes + subtle deterministic jitter
            uint jitterBits = (childUid >> 8) & 0xFFu;
            float jitterYaw = ((jitterBits / 255f) - 0.5f) * 6.0f;
            float jitterPitch = ((((childUid >> 16) & 0xFFu) / 255f) - 0.5f) * 3.5f;

            yawOffsetDeg = col * 18.0f + row * 7.0f + jitterYaw;
            if (index == count - 1)
            {
                // Final GrandFinale shoots nearly vertical above the center tube
                yawOffsetDeg = jitterYaw * 0.4f;
                pitchDeg = 85.0f;
            }
            else
            {
                pitchDeg = 82.0f - Math.Abs(col) * 4.5f - Math.Abs(row) * 2.5f + jitterPitch;
                if (pitchDeg < 70f) pitchDeg = 70f;
                if (pitchDeg > 88f) pitchDeg = 88f;
            }
        }

        public static FireworkVec3 BuildLaunchDirection(float worldYawDeg, float yawOffsetDeg, float pitchDeg)
        {
            double totalYawRad = (worldYawDeg + yawOffsetDeg) * (Math.PI / 180.0);
            double pitchRad = pitchDeg * (Math.PI / 180.0);
            double cosPitch = Math.Cos(pitchRad);

            double x = cosPitch * Math.Sin(totalYawRad);
            double y = Math.Sin(pitchRad);
            double z = cosPitch * Math.Cos(totalYawRad);

            double len = Math.Sqrt(x * x + y * y + z * z);
            if (len < 1e-6)
                return new FireworkVec3(0f, 1f, 0f);

            return new FireworkVec3((float)(x / len), (float)(y / len), (float)(z / len));
        }

        public static float ComputeTotalShowDuration(in FireworkShowData show)
        {
            float maxEnd = FuseDurationSeconds + 1.0f;
            for (int i = 0; i < show.RocketCount; i++)
            {
                GetRocketSpec(show, i, out _, out FireworkStyle st, out float fireAt, out _, out _, out _);
                float end = fireAt + FireworkPalette.TotalDurationSeconds(st);
                if (end > maxEnd)
                    maxEnd = end;
            }
            return maxEnd + PostShowCrateLingeringSeconds;
        }
    }
}
