using System;
using System.IO;

namespace SailwindNewYearFireworks.Core
{
    // Private persisted-state format only. Never prefix a live packet or compare wall clocks.
    public readonly struct EffectRunStamp
    {
        public const byte Format = 0xC1;
        private const int HeaderSize = 1 + 16 + 8;
        public readonly Guid Run;
        public readonly long TickMs;

        public EffectRunStamp(Guid run, long tickMs) { Run = run; TickMs = tickMs; }
        public bool IsValid => Run != Guid.Empty && TickMs >= 0;

        public bool TryAge(EffectRunStamp now, out double seconds)
        {
            seconds = 0;
            if (!IsValid || !now.IsValid || Run != now.Run) return false;
            long ms = now.TickMs - TickMs; // both are non-negative, so the subtraction cannot overflow
            if (ms < -250) return false; // allow small differences between the two network clock estimates
            seconds = Math.Max(0L, ms) * 0.001;
            return true;
        }

        /// <summary>A missing synchronized sample delays resolution only until the entire event could
        /// have ended since receipt. Receipt itself is an upper bound on the launch instant.</summary>
        public bool TryResolveOwnBaseline(EffectRunStamp now, double receivedRealtime, double nowRealtime,
            double ttlSeconds, out double ageSeconds)
        {
            ageSeconds = -1;
            if (!IsValid || nowRealtime - receivedRealtime >= ttlSeconds) return true;
            if (!now.IsValid) return false;
            if (TryAge(now, out double elapsed)) ageSeconds = elapsed;
            return true;
        }

        public byte[] Wrap(byte[] payload)
        {
            if (!IsValid || payload == null || !LengthAllowed(payload.Length)) return null;
            using (var stream = new MemoryStream(HeaderSize + payload.Length))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Format);
                writer.Write(Run.ToByteArray());
                writer.Write(TickMs);
                writer.Write(payload);
                return stream.ToArray();
            }
        }

        public static bool TryUnwrap(byte[] blob, out EffectRunStamp stamp, out byte[] payload)
        {
            stamp = default; payload = null;
            if (blob == null || !LengthAllowed(blob.Length - HeaderSize) || blob[0] != Format) return false;
            using (var reader = new BinaryReader(new MemoryStream(blob, false)))
            {
                reader.ReadByte();
                var candidate = new EffectRunStamp(new Guid(reader.ReadBytes(16)), reader.ReadInt64());
                if (!candidate.IsValid) return false;
                stamp = candidate;
                payload = reader.ReadBytes(blob.Length - HeaderSize);
                return true;
            }
        }

        private static bool LengthAllowed(int length) => length == FireworkProtocol.ActiveRocketEventBytes || length == FireworkProtocol.ActiveShowEventBytes;
    }
}