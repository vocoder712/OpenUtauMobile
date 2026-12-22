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
    /// Vocaloid 6 singer implementation using the native Vocaloid6 engine (libopenv6.so).
    /// Calls the ov6_* API functions from the Vocaloid6 native library.
    /// </summary>
    class Vocaloid6Singer : USinger {
        // Native Vocaloid6 engine functions (P/Invoke)
        [System.Runtime.InteropServices.DllImport("libopenv6.so", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr ov6_abi_version();

        [System.Runtime.InteropServices.DllImport("libopenv6.so", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr ov6_voice_open(IntPtr voicebank, float sampleRate, int numChannels);

        [System.Runtime.InteropServices.DllImport("libopenv6.so", CallingConvention = CallingConvention.Cdecl)]
        private static extern void ov6_voice_close(IntPtr voice);

        [System.Runtime.InteropServices.DllImport("libopenv6.so", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr ov6_voice_render(IntPtr voice, float[] notes, float[] lyrics, int numNotes, out int samplesCount);

        [System.Runtime.InteropServices.DllImport("libopenv6.so", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr ov6_phonemize(string lyrics, out int phonemeCount);

        [System.Runtime.InteropServices.DllImport("libopenv6.so", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr ov6_phonemes(IntPtr voice, out int phonemeCount);

        [System.Runtime.InteropServices.DllImport("libopenv6.so", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr ov6_speakers(IntPtr voice, out int speakerCount);

        // Voice parameters
        public float SampleRate { get; set; } = 48000.0f;
        public int NumChannels { get; set; } = 2;

        // Voicebank handle
        private IntPtr _voiceHandle = IntPtr.Zero;

        // Voicebank path
        public string VoicebankPath { get; set; } = "";

        // Cached phonemes
        private List<string> _cachedPhonemes = new List<string>();

        public Vocaloid6Singer(Voicebank voicebank) {
            VoicebankPath = voicebank.BasePath;
            SingerType = USingerType.Vocaloid6;
            Voice = "Vocaloid 6";
            BasePath = voicebank.BasePath;
            Id = voicebank.Id;
            Name = voicebank.Name ?? "Vocaloid 6";

            errors = new List<string>();
        }

        public override IList<string> Errors { get; set; }

        public override void FreeMemory() {
            if (_voiceHandle != IntPtr.Zero) {
                ov6_voice_close(_voiceHandle);
                _voiceHandle = IntPtr.Zero;
            }
            Log.Information($"Freeing memory for Vocaloid 6 singer {Id}");
        }

        /// <summary>
        /// Open the voicebank for synthesis.
        /// </summary>
        /// <returns>True if successful</returns>
        public bool OpenVoicebank() {
            try {
                // Get API version first
                var apiVersionPtr = ov6_abi_version();
                var apiVersion = Marshal.PtrToStringAnsi(apiVersionPtr);
                Log.Information($"Vocaloid6 API version: {apiVersion}");

                // Load the voicebank
                _voiceHandle = ov6_voice_open(
                    new IntPtr(VoicebankPath.ToCharArray()), // TODO: Properly pass voicebank path
                    SampleRate,
                    NumChannels);

                if (_voiceHandle == IntPtr.Zero) {
                    Log.Error("Failed to open Vocaloid6 voicebank");
                    return false;
                }

                Log.Information($"Vocaloid6 voicebank opened: {VoicebankPath}");
                return true;
            } catch (Exception ex) {
                Log.Error(ex, "Error opening Vocaloid6 voicebank");
                return false;
            }
        }

        /// <summary>
        /// Render audio for a phrase.
        /// </summary>
        /// <param name="notes">The notes to synthesize</param>
        /// <param name="lyrics">The lyric text</param>
        /// <param out="samples">The output audio samples</param>
        /// <returns>Number of samples rendered</returns>
        public int RenderPhrase(IList<Note> notes, string lyrics, out float[] samples) {
            int samplesCount = 0;

            try {
                // Convert notes to array
                var notesArray = notes?.Select(n => n.Frequency).ToArray() ?? Array<float>.Empty;
                
                // Convert lyrics
                var lyricsBytes = System.Text.Encoding.UTF8.GetBytes(lyrics ?? "");
                
                var result = ov6_voice_render(
                    _voiceHandle,
                    notesArray,
                    lyricsBytes,
                    notes.Count,
                    out samplesCount);

                samples = new float[samplesCount];
                // TODO: Copy rendered samples from result pointer
                // Marshal.Copy(result, samples, 0, samplesCount);

                return samplesCount;
            } catch (Exception ex) {
                Log.Error(ex, "Error rendering Vocaloid6 phrase");
                samples = Array<float>.Empty;
                return 0;
            }
        }

        /// <summary>
        /// Phonemize lyrics text.
        /// </summary>
        /// <param name="lyrics">The lyric text</param>
        /// <param out="phonemes">The output phonemes</param>
        public void PhonemizeLyrics(string lyrics, out List<string> phonemes) {
            try {
                var ptr = ov6_phonemize(lyrics, out int phonemeCount);
                phonemes = new List<string>();
                // TODO: Parse phonemes from ptr
                // for (int i = 0; i < phonemeCount; i++) {
                //     phonemes.Add(/* parse from ptr */);
                // }
            } catch (Exception ex) {
                Log.Error(ex, "Error phonemizing lyrics");
                phonemes = new List<string>();
            }
        }

        /// <summary>
        /// Get available phonemes for the voicebank.
        /// </summary>
        /// <param out="phonemes">The list of phonemes</param>
        public void GetPhonemes(out List<string> phonemes) {
            try {
                var ptr = ov6_phonemes(_voiceHandle, out int phonemeCount);
                phonemes = new List<string>();
                // TODO: Parse phonemes from ptr
            } catch (Exception ex) {
                Log.Error(ex, "Error getting phonemes");
                phonemes = new List<string>();
            }
        }

        /// <summary>
        /// Get available speakers for the voicebank.
        /// </summary>
        /// <param out="speakers">The list of speakers</param>
        public void GetSpeakers(out List<string> speakers) {
            try {
                var ptr = ov6_speakers(_voiceHandle, out int speakerCount);
                speakers = new List<string>();
                // TODO: Parse speakers from ptr
            } catch (Exception ex) {
                Log.Error(ex, "Error getting speakers");
                speakers = new List<string>();
            }
        }
    }
}
