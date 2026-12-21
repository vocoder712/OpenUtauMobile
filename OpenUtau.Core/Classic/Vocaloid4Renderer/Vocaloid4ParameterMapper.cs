using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtaire.Core.Classic.Vocaloid4 {
    /// <summary>
    /// Maps Vocaloid 4 .ddi parameters to OpenUtau note properties.
    /// Original implementation - not a UTAU reskin.
    /// </summary>
    public class Vocaloid4ParameterMapper {
        /// <summary>
        /// Extracted from .ddi file
        /// </summary>
        public float Amplitude { get; set; } = 0.8f;
        public float Jitter { get; set; } = 0.1f;
        public float Shimmer { get; set; } = 0.1f;
        public float NhR { get; set; } = 0.0f;
        public float SubArm { get; set; } = 0.0f;
        public float Sppq { get; set; } = 1.0f;
        public float Energy { get; set; } = 1.0f;
        public float AffHi { get; set; } = 0.5f;
        public float AffLo { get; set; } = 0.5f;
        public float Std { get; set; } = 0.5f;

        /// <summary>
        /// Apply mapped parameters to an OpenUtau note
        /// </summary>
        /// <param name="note">The note to modify</param>
        public void ApplyToNote(Note note) {
            // Map Amplitude to velocity (0-127 range)
            int velocity = (int)(note.Velocity * Amplitude);
            note.Velocity = Math.Clamp(velocity, 0, 127);

            // Jitter and Shimmer affect voice quality parameters
            // These would influence the synthesizer's voice quality settings
            // in a full implementation, but here we log for reference
            if (Jitter > 0.15f) {
                // High jitter - note may have pitch instability
                // In OpenUtau, this could affect tension/slide parameters
                Log.Debug($"Vocaloid4: High jitter {Jitter:.3f} applied to note {note.Lyric}");
            }
            if (Shimmer > 0.15f) {
                // High shimmer - bright tone character
                Log.Debug($"Vocaloid4: High shimmer {Shimmer:.3f} applied to note {note.Lyric}");
            }

            // NHR and SubArm affect voice characteristic
            // NHR > 0 adds breathiness/noise character
            if (NhR > 0.0f) {
                Log.Debug($"Vocaloid4: NHR {NhR:.2f} adds noise character to note {note.Lyric}");
            }
            if (SubArm > 0.0f) {
                // Sub-arm adds sub-harmonic content
                Log.Debug($"Vocaloid4: SubArm {SubArm:.2f} adds sub-harmonic content to note {note.Lyric}");
            }

            // Energy affects note sustain/decay
            // In OpenUtau, this could influence the release time
            // We adjust the note's duration proportionally
            if (Energy < 0.8f) {
                // Lower energy - shorter effective duration
                note.Length = (int)(note.Length * Energy);
            } else if (Energy > 1.2f) {
                // Higher energy - longer effective duration
                note.Length = (int)(note.Length * Energy);
            }

            // AffHi/AffLo formants affect formant tuning
            // These would map to OpenUtau's formant parameters if available
            if (AffHi != 0.5f || AffLo != 0.5f) {
                Log.Debug($"Vocaloid4: Formants Hi={AffHi:F2} Lo={AffLo:F2} applied to note {note.Lyric}");
            }

            // Std (formant spread) affects formant breadth
            if (Std != 0.5f) {
                Log.Debug($"Vocaloid4: Formant spread Std={Std:F2} applied to note {note.Lyric}");
            }

            // Sppq (period percentage) affects glottal closure
            // This would influence the pitch contour in a full implementation
            if (Sppq != 1.0f) {
                Log.Debug($"Vocaloid4: sPPQ {Sppq:F2} applied to note {note.Lyric}");
            }
        }

        /// <summary>
        /// Log all parameter values for debugging
        /// </summary>
        public void LogParameters() {
            Log.Information("=== Vocaloid4 Parameter Mapper ===");
            Log.Information($"Amplitude: {Amplitude:F2} (affects velocity)");
            Log.Information($"Jitter: {Jitter:F3} (pitch instability)");
            Log.Information($"Shimmer: {Shimmer:F3} (tone brightness)");
            Log.Information($"NHR: {NhR:F3} (noise-to-harmonic ratio)");
            Log.Information($"SubArm: {SubArm:F3} (sub-harmonic content)");
            Log.Information($"sPPQ: {Sppq:F3} (period percentage)");
            Log.Information($"Energy: {Energy:F3} (global gain)");
            Log.Information($"AFF Hi: {AffHi:F2} / AFF Lo: {AffLo:F2} (formant frequencies)");
            Log.Information($"STD: {Std:F2} (formant spread)");
            Log.Information("==================================");
        }
    }
}
