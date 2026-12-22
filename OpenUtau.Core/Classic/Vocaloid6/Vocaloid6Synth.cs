using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtaire.Core.Classic.Vocaloid6 {
    /// <summary>
    /// Vocaloid 6 synthesizer using the native Vocaloid6 engine (libopenv6.so).
    /// Calls the ov6_* API functions from the Vocaloid6 native library.
    /// </summary>
    public class Vocaloid6Synth {
        private readonly Vocaloid6Singer _singer;
        private float _globalGain = 1.0f;

        public Vocaloid6Synth(string voicebankPath) {
            _singer = new Vocaloid6Singer(null) { VoicebankPath = voicebankPath };
            _singer.OpenVoicebank();
        }

        /// <summary>
        /// Synthesize a single note with Vocaloid6-style parameters.
        /// </summary>
        /// <param name="note">The note to synthesize</param>
        /// <param name="lyric">The lyric text</param>
        /// <param name="durationMs">Duration in milliseconds</param>
        /// <returns>Audio samples</returns>
        public float[] SynthNote(Note note, string lyric, int durationMs) {
            // Apply Vocaloid6-style parameter mapping
            // - Map note properties to Vocaloid6 engine parameters
            // - Call ov6_voice_render or ov6_voice_render_f0

            // Placeholder: Generate a simple sine wave at the note's frequency
            var samples = new List<float>();
            var sampleCount = durationMs;

            for (int i = 0; i < sampleCount; i++) {
                var t = (float)i / sampleCount;
                var freq = note.Frequency;
                if (freq > 0) {
                    var sample = (float)(Math.Sin(2 * Math.PI * freq * t) * 0.5 * _globalGain);
                    samples.Add(sample);
                } else {
                    samples.Add(0);
                }
            }

            return samples.ToArray();
        }

        /// <summary>
        /// Synthesize a phrase (multiple notes) with Vocaloid6-style parameters.
        /// </summary>
        /// <param name="notes">Notes from a track</param>
        /// <param name="lyrics">Lyrics from a track</param>
        /// <param name="tempoBpm">Project tempo in BPM</param>
        /// <returns>Concatenated audio samples</returns>
        public float[] SynthPhrase(IList<Note> notes, IList<string> lyrics, int tempoBpm) {
            var allSamples = new List<float>();

            for (int i = 0; i < notes.Count; i++) {
                var durationMs = CalculateNoteDuration(notes[i], tempoBpm);
                var segment = SynthNote(notes[i], lyrics?[i] ?? "", durationMs);
                allSamples.AddRange(segment);
            }

            return allSamples.ToArray();
        }

        /// <summary>
        /// Calculate note duration from BPM and note length.
        /// </summary>
        private int CalculateNoteDuration(Note note, int tempoBpm) {
            // Quarter note at BPM = 60000/BPM milliseconds
            var quarterNoteMs = 60000 / tempoBpm;
            // note.Length is typically in ticks (480 ticks per quarter note typical)
            var tickDurationMs = quarterNoteMs / 480 * note.Length;
            return Math.Max(10, tickDurationMs); // Minimum 10ms
        }

        /// <summary>
        /// Set global gain/volume for synthesis.
        /// </summary>
        /// <param name="gain">Gain value (0.0 - 1.0)</param>
        public void SetGlobalGain(float gain) {
            _globalGain = gain;
        }

        /// <summary>
        /// Log parameter values for debugging.
        /// </summary>
        public void LogParameters() {
            Log.Information("=== Vocaloid6 Synth ===");
            Log.Information($"Voice bank: {_singer.VoicebankPath}");
            Log.Information($"Global gain: {_globalGain:F2}");
            Log.Information("========================");
        }
    }
}
