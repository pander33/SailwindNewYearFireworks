namespace SailwindNewYearFireworks.Core
{
    public readonly struct FireworkRgb
    {
        public readonly float R;
        public readonly float G;
        public readonly float B;

        public FireworkRgb(float r, float g, float b)
        {
            R = r;
            G = g;
            B = b;
        }
    }

    public enum FireworkStyle : byte
    {
        ChrysanthemumGold = 0,
        PeonyFestive = 1,
        WillowSilver = 2,
        FrostStar = 3,
        CrackleRainbow = 4,
        GrandFinale = 5,
    }

    public enum FireworkSelection : byte
    {
        ChrysanthemumGold = 0,
        PeonyFestive = 1,
        WillowSilver = 2,
        FrostStar = 3,
        CrackleRainbow = 4,
        GrandFinale = 5,
        FestiveMix = 6,
    }

    public enum FireworkAudioMode : byte
    {
        RealHybrid = 0,
        Procedural = 1,
    }

    /// <summary>
    /// Pyrotechnic shell catalog, palette definitions, and deterministic timings. Pure C#.
    /// </summary>
    public static class FireworkPalette
    {
        public const int StyleCount = 6;
        public const int SelectionCount = 7;
        public const float MaxRocketDurationSeconds = 7.60f;

        public static bool IsValidStyle(byte raw)
        {
            return raw <= (byte)FireworkStyle.GrandFinale;
        }

        public static bool IsValidSelection(byte raw)
        {
            return raw <= (byte)FireworkSelection.FestiveMix;
        }

        public static FireworkStyle SanitizeStyle(FireworkStyle style)
        {
            return IsValidStyle((byte)style) ? style : FireworkStyle.ChrysanthemumGold;
        }

        public static FireworkSelection SanitizeSelection(FireworkSelection selection)
        {
            return IsValidSelection((byte)selection) ? selection : FireworkSelection.FestiveMix;
        }

        public static FireworkSelection CycleNextSelection(FireworkSelection current)
        {
            byte raw = (byte)current;
            if (!IsValidSelection(raw))
                return FireworkSelection.FestiveMix;
            return (FireworkSelection)((raw + 1) % SelectionCount);
        }

        public static FireworkStyle ResolveStyleForRocket(FireworkSelection selection, uint uid)
        {
            FireworkSelection safe = SanitizeSelection(selection);
            if (safe != FireworkSelection.FestiveMix)
                return (FireworkStyle)(byte)safe;

            uint mixed = (uid ^ (uid >> 16)) * 2654435761u;
            return (FireworkStyle)((mixed ^ (mixed >> 8)) % StyleCount);
        }

        public static string DisplayName(FireworkStyle style)
        {
            switch (SanitizeStyle(style))
            {
                case FireworkStyle.ChrysanthemumGold: return "Golden Chrysanthemum";
                case FireworkStyle.PeonyFestive: return "Emerald & Ruby Peony";
                case FireworkStyle.WillowSilver: return "Silver Willow";
                case FireworkStyle.FrostStar: return "Frost Star & Ring";
                case FireworkStyle.CrackleRainbow: return "Rainbow Crackle";
                case FireworkStyle.GrandFinale: return "Grand Finale";
                default: return "Golden Chrysanthemum";
            }
        }

        public static string SelectionDisplayName(FireworkSelection selection)
        {
            FireworkSelection safe = SanitizeSelection(selection);
            if (safe == FireworkSelection.FestiveMix)
                return "Festive Mix (All)";
            return DisplayName((FireworkStyle)(byte)safe);
        }

        public static FireworkRgb PrimaryRgb(FireworkStyle style)
        {
            switch (SanitizeStyle(style))
            {
                case FireworkStyle.ChrysanthemumGold: return new FireworkRgb(1.00f, 0.78f, 0.24f);
                case FireworkStyle.PeonyFestive: return new FireworkRgb(1.00f, 0.16f, 0.24f);
                case FireworkStyle.WillowSilver: return new FireworkRgb(0.96f, 0.88f, 0.68f);
                case FireworkStyle.FrostStar: return new FireworkRgb(0.38f, 0.86f, 1.00f);
                case FireworkStyle.CrackleRainbow: return new FireworkRgb(1.00f, 0.42f, 0.92f);
                case FireworkStyle.GrandFinale: return new FireworkRgb(1.00f, 0.26f, 0.16f);
                default: return new FireworkRgb(1.00f, 0.78f, 0.24f);
            }
        }

        public static FireworkRgb SecondaryRgb(FireworkStyle style)
        {
            switch (SanitizeStyle(style))
            {
                case FireworkStyle.ChrysanthemumGold: return new FireworkRgb(1.00f, 0.56f, 0.12f);
                case FireworkStyle.PeonyFestive: return new FireworkRgb(0.16f, 0.96f, 0.46f);
                case FireworkStyle.WillowSilver: return new FireworkRgb(0.84f, 0.90f, 1.00f);
                case FireworkStyle.FrostStar: return new FireworkRgb(0.92f, 0.97f, 1.00f);
                case FireworkStyle.CrackleRainbow: return new FireworkRgb(0.24f, 0.96f, 0.72f);
                case FireworkStyle.GrandFinale: return new FireworkRgb(1.00f, 0.84f, 0.28f);
                default: return new FireworkRgb(1.00f, 0.56f, 0.12f);
            }
        }

        public static FireworkRgb HotCoreRgb(FireworkStyle style)
        {
            switch (SanitizeStyle(style))
            {
                case FireworkStyle.ChrysanthemumGold: return new FireworkRgb(1.00f, 0.96f, 0.80f);
                case FireworkStyle.PeonyFestive: return new FireworkRgb(1.00f, 0.82f, 0.84f);
                case FireworkStyle.WillowSilver: return new FireworkRgb(1.00f, 0.98f, 0.92f);
                case FireworkStyle.FrostStar: return new FireworkRgb(0.88f, 0.98f, 1.00f);
                case FireworkStyle.CrackleRainbow: return new FireworkRgb(1.00f, 0.95f, 0.98f);
                case FireworkStyle.GrandFinale: return new FireworkRgb(1.00f, 0.92f, 0.72f);
                default: return new FireworkRgb(1.00f, 0.96f, 0.80f);
            }
        }

        public static FireworkRgb SelectionSwatchPrimary(FireworkSelection selection)
        {
            FireworkSelection safe = SanitizeSelection(selection);
            if (safe == FireworkSelection.FestiveMix)
                return new FireworkRgb(1.00f, 0.80f, 0.24f);
            return PrimaryRgb((FireworkStyle)(byte)safe);
        }

        public static FireworkRgb SelectionSwatchSecondary(FireworkSelection selection)
        {
            FireworkSelection safe = SanitizeSelection(selection);
            if (safe == FireworkSelection.FestiveMix)
                return new FireworkRgb(0.18f, 0.94f, 0.52f);
            return SecondaryRgb((FireworkStyle)(byte)safe);
        }

        public static float AscentDurationSeconds(FireworkStyle style)
        {
            switch (SanitizeStyle(style))
            {
                case FireworkStyle.ChrysanthemumGold: return 1.75f;
                case FireworkStyle.PeonyFestive: return 1.65f;
                case FireworkStyle.WillowSilver: return 1.85f;
                case FireworkStyle.FrostStar: return 1.70f;
                case FireworkStyle.CrackleRainbow: return 1.75f;
                case FireworkStyle.GrandFinale: return 1.95f;
                default: return 1.75f;
            }
        }

        public static float BurstDurationSeconds(FireworkStyle style)
        {
            switch (SanitizeStyle(style))
            {
                case FireworkStyle.ChrysanthemumGold: return 3.80f;
                case FireworkStyle.PeonyFestive: return 3.50f;
                case FireworkStyle.WillowSilver: return 5.20f;
                case FireworkStyle.FrostStar: return 3.80f;
                case FireworkStyle.CrackleRainbow: return 4.20f;
                case FireworkStyle.GrandFinale: return 5.00f;
                default: return 3.80f;
            }
        }

        public static float TotalDurationSeconds(FireworkStyle style)
        {
            return AscentDurationSeconds(style) + BurstDurationSeconds(style);
        }

        public static float LightRangeMultiplier(FireworkStyle style)
        {
            switch (SanitizeStyle(style))
            {
                case FireworkStyle.ChrysanthemumGold: return 1.15f;
                case FireworkStyle.PeonyFestive: return 1.10f;
                case FireworkStyle.WillowSilver: return 1.05f;
                case FireworkStyle.FrostStar: return 1.15f;
                case FireworkStyle.CrackleRainbow: return 1.15f;
                case FireworkStyle.GrandFinale: return 1.35f;
                default: return 1.10f;
            }
        }
    }
}
