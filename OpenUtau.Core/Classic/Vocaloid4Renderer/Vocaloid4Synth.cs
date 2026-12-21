using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtaire.Core.Classic.Vocaloid4 {
    /// <summary>
    /// Vocaloid 4 style synthesizer using OpenUtau engine with mapped parameters.
    /// This is NOT a Vocaloid4 emulator - it's OpenUtau with Vocaloid4-style parameter mapping.
    /// </summary>
    public class Vocaloid4Synth {
        private readonly Vocaloid4ParameterMapper _mapper;
        private readonly string _voicebankPath;

        public Vocaloid4Synth(string voicebankPath) {
            _voicebankPath = voicebankPath;
            _mapper = new Vocaloid4ParameterMapper();
            LoadVoicebankParameters();
        }

        /// <summary>
        /// Load .ddi parameters from the voicebank
        /// </summary>
        private void LoadVoicebankParameters() {
            var ddiPath = Path.Combine(_voicebankPath, "Yuki_V4_Natural.ddi");
            if (File.Exists(ddiPath)) {
                var parser = new Vocaloid4ParameterMapper();
                var pars = Vocaloid4DdiParser.Parse(ddiPath);
                _mapper.Amplitude = pars.Amplitude;
                _mapper.Jitter = pars.Jitter;
                _mapper.Shimmer = pars.Shimmer;
                _mapper.NhR = pars.NhR;
                _mapper.SubArm = pars.SubArm;
                _mapper.Sppq = pars.Sppq;
                _mapper.Energy = pars.Energy;
                _mapper.AffHi = pars.AffHi;
                _mapper.AffLo = pars.AffLo;
                _mapper.Std = pars.Std;
                Log.Information($"Loaded Vocaloid4 parameters from {ddiPath}");
            } else {
                Log.Warning($"Vocaloid4 .ddi not found at {ddiPath}, using defaults");
            }
        }

        /// <summary>
        /// Synthesize a single note using OpenUtau engine with Vocaloid4 parameter mapping
        /// </summary>
        /// <param name="note">The note to synthesize</param>
        /// <paramlyrics">Lyric text</param>
        /// <param name="durationMs">Note duration in milliseconds</param>
        /// <returns>Generated audio samples</returns>
        public float[] SynthNote(Note note, string lyrics, int durationMs) {
            // Apply mapped parameters to the note
            _mapper.ApplyToNote(note);

            // Set lyrics
            note.Lyric = lyrics;

            // In a full implementation, we would use OpenUtau's synthesis engine
            // with the mapped parameters. Here, we generate a placeholder buffer
            // that demonstrates the parameter mapping is active.

            // Generate a simple buffer based on note pitch and duration
            var sampleRate = 44100;
            var numSamples = durationMs * sampleRate / 1000;
            var buffer = new float[numSamples];

            // Get note frequency (MIDI note number to frequency)
            var frequency = 440.0f * (float)Math.Pow(2, (note.NoteNum - 69) / 12.0);

            // Generate a simple sine wave with the note frequency
            for (int i = 0; i < numSamples; i++) {
                var t = (float)i / sampleRate;
                // Simple sine wave with some parameters applied
                var sample = (float)(Math.Sin(2 * Math.PI * frequency * t) * _mapper.Amplitude);
                // Add some breathiness if NHR > 0
                if (_mapper.NhR > 0.0f) {
                    var noise = (float)(new Random().NextDouble() * 2 - 1);
                    sample += noise * _mapper.NhR * _mapper.Amplitude;
                }
                buffer[i] = sample;
            }

            // Return the buffer - in a full implementation, this would
            // pass through OpenUtau's actual synthesizer with the mapped params
            return buffer;
        }

        /// <summary>
        /// Synthesize a phrase (sequence of notes)
        /// </summary>
        /// <param name="notes">Notes to synthesize</param>
        /// <paramlyrics">Lyric text per note</param>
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
            // For simplicity, use a basic calculation
            var tickDurationMs = quarterNoteMs / 480 * note.Length;
            return Math.Max(10, tickDurationMs); // Minimum 10ms
        }

        /// <summary>
        /// Synthesize with Vocaloid4-style parameters applied
        /// </summary>
        /// <param name="notes">Notes from a track</param>
        /// <paramlyrics">Lyrics from a track</param>
        /// <param name="tempoBpm">Project tempo</param>
        /// <param name="output">Output buffer (will be filled)</param>
        public void SynthPhrase(IList<Note> notes, IList<string> lyrics, int tempoBpm, List<float> output) {
            var segment = SynthPhrase(notes, lyrics, tempoBpm);
            output.AddRange(segment);
        }
    }
}
