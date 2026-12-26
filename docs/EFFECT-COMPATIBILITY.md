# New Year fireworks: late joins

Live rockets and mortar shows still use the same packet IDs and payloads. Their arrival and playback do not depend on either PC's wall clock.

Only the optional, short-lived player-state value for a late join is wrapped: format 0xC1, WorldServer run GUID (16 bytes), synchronized launch tick (Int64 milliseconds, little-endian), then the existing event payload. It is not a new game protocol or item schema. A joining client waits briefly for a sampled clock and replays a still-active effect only in that same run, without replaying the launch sound. A restarted server cannot revive a previous run's effect. Without a clock sample for the entire effect lifetime after receipt, the owner retires that observed key revision once (CAS); this cannot delete a newer launch or another player's value. A timed expiry after a valid clock sample also retains the original observed revision. Locally published effects acquire that witness only from their matching owner state echo; no unconditional active-key deletion is used.

With an older mod or Co-op runtime, or a connection without a scoped run clock, an unverifiable cosmetic late-join replay is skipped; live effects, preferences and style selection are unaffected. Old readers reject the envelope by format/length. No host or client UTC offset is used to calculate age.
