using System;

namespace SailwindNewYearFireworks.Core
{
    public struct FireworkAscentSample
    {
        public FireworkVec3 RealPosition;
        public FireworkVec3 VelocityReal;
        public bool Detonated;
        public bool Quenched;
        public float TrailLuminosity;
    }

    /// <summary>
    /// Deterministic analytical rocket ascent in origin-stable Real Space so every machine
    /// reaches the identical burst apex without continuous network updates. Pure C#.
    /// </summary>
    public static class FireworkBallistics
    {
        public const float SeaQuenchHeightY = 0.20f;
        public const float InitialLaunchSpeed = 88.0f;
        public const float AscentDragK = 0.46f;
        public const float Gravity = 9.81f;

        private const float SpiralAmplitude = 0.55f;
        private const float SpiralCycles = 3.2f;

        public static FireworkVec3 EvaluateApex(in FireworkLaunchData launch)
        {
            float ascentDur = FireworkPalette.AscentDurationSeconds(launch.Style);
            return EvaluatePositionUnchecked(launch, ascentDur);
        }

        public static FireworkAscentSample EvaluateAscent(in FireworkLaunchData launch, float ageSeconds)
        {
            float ascentDur = FireworkPalette.AscentDurationSeconds(launch.Style);
            if (float.IsNaN(ageSeconds) || float.IsInfinity(ageSeconds) || ageSeconds < 0f)
            {
                return new FireworkAscentSample
                {
                    RealPosition = launch.OriginReal,
                    VelocityReal = new FireworkVec3(0f, 0f, 0f),
                    Detonated = false,
                    Quenched = float.IsNaN(ageSeconds) || float.IsInfinity(ageSeconds),
                    TrailLuminosity = 0f,
                };
            }

            if (ageSeconds >= ascentDur)
            {
                return new FireworkAscentSample
                {
                    RealPosition = EvaluatePositionUnchecked(launch, ascentDur),
                    VelocityReal = EvaluateVelocityUnchecked(launch, ascentDur),
                    Detonated = true,
                    Quenched = false,
                    TrailLuminosity = 0f,
                };
            }

            FireworkVec3 pos = EvaluatePositionUnchecked(launch, ageSeconds);
            bool quenched = ageSeconds > 0.20f && pos.Y <= SeaQuenchHeightY;

            float frac = ascentDur > 0.001f ? ageSeconds / ascentDur : 1f;
            float lum = quenched ? 0f : (0.78f + 0.28f * (float)Math.Sin(ageSeconds * 43.0 + (launch.RocketUid & 0xFFu) * 0.1f) + 0.22f * frac);

            return new FireworkAscentSample
            {
                RealPosition = pos,
                VelocityReal = EvaluateVelocityUnchecked(launch, ageSeconds),
                Detonated = false,
                Quenched = quenched,
                TrailLuminosity = lum < 0f ? 0f : lum,
            };
        }

        private static FireworkVec3 EvaluatePositionUnchecked(in FireworkLaunchData launch, float t)
        {
            float ascentDur = FireworkPalette.AscentDurationSeconds(launch.Style);
            if (t < 0f) t = 0f;
            if (t > ascentDur) t = ascentDur;

            double expKt = Math.Exp(-AscentDragK * t);
            double oneMinusExp = 1.0 - expKt;
            double dragScale = oneMinusExp / AscentDragK;

            double vx0 = InitialLaunchSpeed * launch.Direction.X;
            double vy0 = InitialLaunchSpeed * launch.Direction.Y;
            double vz0 = InitialLaunchSpeed * launch.Direction.Z;

            double gravityDrop = -(Gravity / AscentDragK) * t + (Gravity / (AscentDragK * AscentDragK)) * oneMinusExp;

            double x = launch.OriginReal.X + vx0 * dragScale;
            double y = launch.OriginReal.Y + vy0 * dragScale + gravityDrop;
            double z = launch.OriginReal.Z + vz0 * dragScale;

            // Gentle deterministic spiral wobble along horizontal axes that tapers cleanly to 0 at t=0 and apex
            double frac = ascentDur > 0.001f ? t / ascentDur : 1.0;
            double envelope = Math.Sin(Math.PI * frac);
            double amp = SpiralAmplitude * envelope * envelope;
            double phase = (launch.RocketUid % 628u) * 0.01 + frac * SpiralCycles * Math.PI * 2.0;

            x += Math.Cos(phase) * amp + 0.08 * launch.WindX * t;
            z += Math.Sin(phase) * amp + 0.08 * launch.WindZ * t;

            return new FireworkVec3((float)x, (float)y, (float)z);
        }

        private static FireworkVec3 EvaluateVelocityUnchecked(in FireworkLaunchData launch, float t)
        {
            float ascentDur = FireworkPalette.AscentDurationSeconds(launch.Style);
            if (t < 0f) t = 0f;
            if (t > ascentDur) t = ascentDur;

            double expKt = Math.Exp(-AscentDragK * t);
            double vx = InitialLaunchSpeed * launch.Direction.X * expKt + 0.08 * launch.WindX;
            double vy = (InitialLaunchSpeed * launch.Direction.Y + Gravity / AscentDragK) * expKt - Gravity / AscentDragK;
            double vz = InitialLaunchSpeed * launch.Direction.Z * expKt + 0.08 * launch.WindZ;

            return new FireworkVec3((float)vx, (float)vy, (float)vz);
        }
    }
}
