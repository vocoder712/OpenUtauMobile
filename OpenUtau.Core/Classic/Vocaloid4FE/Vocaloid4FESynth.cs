using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtaire.Core.Classic.Vocaloid4FE {
    /// <summary>
    /// Vocaloid 4 FE style synthesizer using OpenUtau engine with mapped parameters.
    /// This is NOT a Vocaloid4 FE emulator - it's OpenUtau with Vocaloid4 FE-style parameter mapping.
    /// </summary>
    public class Vocaloid4FESynth {
        private readonly Vocaloid4FEParameterMapper _mapper;
        private readonly string _voicebankPath;

        public Vocaloid4FESynth(string voicebankPath) {
            _voicebankPath = voicebankPath;
            _mapper = new Vocaloid4FEParameterMapper();
            LoadVoicebankParameters();
        }

        /// <summary>
        /// Load .ddi parameters from the voicebank
        /// </summary>
        private void LoadVoicebankParameters() {
            var ddiPath = Path.Combine(_voicebankPath, "Yuki_V4_FE_Natural.ddi");
            if (File.Exists(ddiPath)) {
                var parser = new Vocaloid4FEParameters();
                parser.Parse(ddiPath);
                _mapper.Amplitude = parser.Amplitude;
                _mapper.Jitter = parser.Jitter;
                _mapper.Shimmer = parser.Shimmer;
                _mapper.NhR = parser.NhR;
                _mapper.SubArm = parser.SubArm;
                _mapper.Sppq = parser.Sppq;
                _mapper.Energy = parser.Energy;
                _mapper.AffHi = parser.AffHi;
                _mapper.AffLo = parser.AffLo;
                _mapper.Std = parser.Std;
                Log.Information($"Loaded Vocaloid 4 FE parameters from {ddiPath}");
            } else {
                Log.Warning($"Vocaloid 4 FE .ddi not found at {ddiPath}, using defaults");
            }
        }

        /// <summary>
        /// Synthesize a single note with Vocaloid4 FE-style parameters applied
        /// </summary>
        /// <param name="note">The note to synthesize</param>
        /// <param name="lyric">The lyric text</param>
        /// <param name="durationMs">Duration in milliseconds</param>
        /// <returns>Audio samples</returns>
        public float[] SynthNote(Note note, string lyric, int durationMs) {
            var samples = new List<float>();

            // Apply parameters to note
            _mapper.ApplyToNote(note);

            // Generate basic audio - this is a placeholder for actual synthesis
            // In a full implementation, this would use the OpenUtau synthesis engine
            // with the mapped Vocaloid4 FE parameters
            var sampleCount = durationMs;
            for (int i = 0; i < sampleCount; i++) {
                // Simple placeholder: generate a sine wave at the note's pitch
                var t = (float)i / sampleCount;
                var freq = note.Frequency;
                if (freq > 0) {
                    var sample = (float)(Math.Sin(2 * Math.PI * freq * t) * 0.5);
                    samples.Add(sample);
                } else {
                    samples.Add(0);
                }
            }

            return samples.ToArray();
        }

        /// <summary>
        /// Synthesize a phrase (multiple notes) with Vocaloid4 FE-style parameters applied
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
        /// Calculate note duration from BPM and note length
        /// </summary>
        private int CalculateNoteDuration(Note note, int tempoBpm) {
            // Quarter note at BPM = 60000/BPM milliseconds
            var quarterNoteMs = 60000 / tempoBpm;
            // note.Length is typically in ticks (480 ticks per quarter note typical)
            var tickDurationMs = quarterNoteMs / 480 * note.Length;
            return Math.Max(10, tickDurationMs); // Minimum 10ms
        }

        /// <summary>
        /// Log parsed parameter values for debugging
        /// </summary>
        public void LogParameters() {
            Log.Information("=== Vocaloid4FE Synth ===");
            Log.Information($"Voice bank: {_voicebankPath}");
            _mapper.LogParameters();
            Log.Information("==========================");
        }
    }
}
