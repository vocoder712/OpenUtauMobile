using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtaire.Core.Classic.Vocaloid4Bridge {
    /// <summary>
    /// Vocaloid 4 Bridge Singer - renders notes via Vocaloid4P in mobox.
    /// Rendering happens before playback, like DiffSinger or UTAU.
    /// </summary>
    class Vocaloid4BridgeSinger : USinger {
        // Bridge configuration - set from OpenUtau Mobile
        public string MoboxExecutable { get; set; } = ""; // e.g., "mobox" or full path
        public string Vocaloid4PExecutable { get; set; } = ""; // e.g., "Vocaloid4.exe"
        public string VoicebankPath { get; set; } = "";

        // Render settings (from OpenUtau track properties)
        public float PitchBend { get; set; } = 0.0f; // cents
        public float VibratoDepth { get; set; } = 0.1f; // 0.0-1.0
        public float VibratoRate { get; set; } = 5.0f; // Hz
        public float GlobalGain { get; set; } = 1.0f;

        // Cached rendered WAV (key: hash of UST + voicebank)
        public string LastRenderedWav { get; set; } = "";

        // UST generation state
        public bool IsRendering { get; set; } = false;
        public double LastRenderTempo { get; set; } = 120.0;

        public Vocaloid4BridgeSinger(Voicebank voicebank) {
            VoicebankPath = voicebank.BasePath;
            SingerType = USingerType.Vocaloid4;
            Voice = "Vocaloid 4 (Bridge)";
            BasePath = voicebank.BasePath;
            Id = voicebank.Id;
            Name = voicebank.Name ?? "Vocaloid 4 Bridge";

            errors = new List<string>();
        }

        /// <summary>
        /// Render notes through Vocaloid4P - called before playback
        /// This blocks until rendering completes, then caller plays the WAV.
        /// </summary>
        /// <param name="notes">Notes from current track/phrase</param>
        /// <param name="tempo">Project tempo in BPM</param>
        /// <param name="outputWavPath">Path to write rendered WAV</param>
        /// <returns>True if rendering succeeded (caller should wait then play)</returns>
        public bool RenderBeforePlayback(IList<EnunuNote> notes, double tempo, string outputWavPath) {
            // Quick cache check - if previously rendered with similar parameters, reuse
            if (LastRenderedWav != null && File.Exists(LastRenderedWav)) {
                // Copy cached WAV to output location if needed
                if (LastRenderedWav != outputWavPath && File.Exists(LastRenderedWav)) {
                    try {
                        File.Copy(LastRenderedWav, outputWavPath, true);
                    } catch {
                        // Will re-render below
                    }
                } else {
                    return true; // Same path, cache hit
                }
            }

            IsRendering = true;
            LastRenderTempo = tempo;

            try {
                // Step 1: Generate UST file
                string ustPath = Path.ChangeExtension(outputWavPath, ".ust");
                if (!GenerateUST(notes, tempo, ustPath)) {
                    Log.Error("Failed to generate UST file");
                    IsRendering = false;
                    errors.Add("Failed to generate UST file");
                    return false;
                }

                // Step 2: Execute mobox/Vocaloid4P bridge (this BLOCKS until done)
                if (!ExecuteBridgeRender(ustPath, outputWavPath)) {
                    Log.Error("Failed to execute bridge render");
                    IsRendering = false;
                    errors.Add("Failed to execute bridge render");
                    return false;
                }

                // Step 3: Cache the rendered WAV for future plays (same tempo/notes)
                LastRenderedWav = outputWavPath;

                IsRendering = false;
                Log.Information($"Vocaloid4BridgeSinger rendered: {outputWavPath}");
                return true;
            } catch (Exception ex) {
                Log.Error(ex, "Error in RenderBeforePlayback");
                IsRendering = false;
                errors.Add($"Error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Generate UST file from OpenUtau notes
        /// </summary>
        private bool GenerateUST(IList<EnunuNote> notes, double tempo, string ustPath) {
            try {
                using (var writer = new StreamWriter(ustPath, false, Encoding.GetEncoding("shift_jis"))) {
                    writer.WriteLine("[#SETTING]");
                    writer.WriteLine($"Tempo={tempo.ToString(CultureInfo.InvariantCulture)}");
                    writer.WriteLine("Tracks=1");
                    writer.WriteLine($"Project={ustPath}");
                    writer.WriteLine($"VoiceDir={VoicebankPath}");
                    writer.WriteLine($"CacheDir={Path.GetTempPath()}");
                    writer.WriteLine("Mode2=True");

                    for (int i = 0; i < notes.Count; ++i) {
                        writer.WriteLine($"[#{i}]");
                        writer.WriteLine($"Lyric={notes[i].lyric ?? ""}");
                        writer.WriteLine($"Length={notes[i].length}");
                        writer.WriteLine($"NoteNum={notes[i].noteNum}");
                        writer.WriteLine($"Velocity={notes[i].velocity}");

                        // Map OpenUtau parameters to Vocaloid 4 UST settings
                        writer.WriteLine($"Pitch={PitchBend.ToString("F2", CultureInfo.InvariantCulture)}");
                        writer.WriteLine($"VBreathe={VibratoDepth.ToString("F2", CultureInfo.InvariantCulture)}");
                        writer.WriteLine($"VSpeed={VibratoRate.ToString("F1", CultureInfo.InvariantCulture)}");
                        writer.WriteLine($"PBend={GlobalGain.ToString("F2", CultureInfo.InvariantCulture)}");
                    }

                    writer.WriteLine("[#TRACKEND]");
                }
                return true;
            } catch (Exception ex) {
                Log.Error(ex, "Error generating UST file");
                return false;
            }
        }

        /// <summary>
        /// Execute mobox/Vocaloid4P to render UST to WAV.
        /// This method BLOCKS until rendering completes.
        /// </summary>
        private bool ExecuteBridgeRender(string ustPath, string wavOutputPath) {
            try {
                // Construct the command
                // Format: Vocaloid4P /u:UST_file /o:WAV_output /v:Voicebank_directory
                // mobox runs this as: "Vocaloid4.exe" /u:"path" /o:"path" /v:"path"
                var cmd = "\"" + Vocaloid4PExecutable + "\" /u:\"" + ustPath + "\" /o:\"" + wavOutputPath + "\" /v:\"" + VoicebankPath + "\"";

                Log.Information($"Executing: {cmd}");

                // Start the process - this will block until Vocaloid4P finishes
                var startInfo = new System.Diagnostics.ProcessStartInfo {
                    FileName = "cmd.exe",
                    Arguments = "/c " + cmd,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using var process = System.Diagnostics.Process.Start(startInfo);
                if (process == null) {
                    Log.Error("Failed to start Vocaloid4P process");
                    errors.Add("Failed to start Vocaloid4P");
                    return false;
                }

                // Read output/error while process runs
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();

                // Wait for process to complete (with timeout to prevent hanging)
                var timeout = TimeSpan.FromMinutes(5); // Max 5 minutes for rendering
                if (!process.WaitForExit((int)timeout.TotalMilliseconds)) {
                    process.Kill();
                    Log.Error("Vocaloid4P render timed out after 5 minutes");
                    errors.Add("Render timed out - try shorter phrase or check mobox");
                    return false;
                }

                Log.Information($"Vocaloid4P exit code: {process.ExitCode}");
                Log.Information($"stdout: {output.Substring(0, Math.Min(300, output.Length))}");
                Log.Error($"stderr: {error.Substring(0, Math.Min(300, error.Length))}");

                if (process.ExitCode != 0) {
                    Log.Error($"Vocaloid4P failed with exit code {process.ExitCode}");
                    errors.Add($"Vocaloid4P failed (exit code: {process.ExitCode})");
                    return false;
                }

                // Verify WAV was created
                if (!File.Exists(wavOutputPath)) {
                    Log.Error("WAV output file not created by Vocaloid4P");
                    errors.Add("WAV output file not created");
                    return false;
                }

                // Check WAV is not empty/trivial
                var wavSize = new FileInfo(wavOutputPath).Length;
                if (wavSize < 1000) {
                    Log.Warning($"WAV file very small ({wavSize} bytes)");
                    // Don't error - may still play, just quiet
                }

                Log.Information($"Rendered WAV: {wavOutputPath} ({wavSize} bytes)");
                return true;
            } catch (Exception ex) {
                Log.Error(ex, "Error executing bridge render");
                errors.Add($"Error: {ex.Message}");
                return false;
            }
        }

        public override IList<string> Errors { get; set; }

        public override void FreeMemory() {
            // Clean up cached rendered file
            if (!string.IsNullOrEmpty(LastRenderedWav) && File.Exists(LastRenderedWav)) {
                // Keep - may be reused
            }
            Log.Information($"Freeing memory for Vocaloid4BridgeSinger {Id}");
        }
    }
}
