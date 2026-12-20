using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtaire.Core.Classic.Vocaloid4Params {
    /// <summary>
    /// Parser for Vocaloid 4 .ddi voice parameter files.
    /// Extracts continuous parameters from the binary format.
    /// </summary>
    public class Vocaloid4DdiParameters {
        // Extracted from .ddi file
        public float PitchBase { get; set; } = 0.0f;
        public float Amplitude { get; set; } = 0.8f;
        public float Jitter { get; set; } = 0.1f;
        public float Shimmer { get; set; } = 0.1f;
        public float NhR { get; set; } = 0.0f;
        public float SubArm { get; set; } = 0.0f;
        public float Sppq { get; set; } = 1.0f;
        public float Energy { get; set; } = 1.0f;

        // Formant parameters
        public float AffHi { get; set; } = 0.5f; // AFF Hi frequency
        public float AffLo { get; set; } = 0.5f; // AFF Lo frequency
        public float Std { get; set; } = 0.5f;   // STD (formant spread)

        // Phoneme category flags (from .ddi)
        public bool UnvoicedPlosives { get; set; } = true;
        public bool VoicedPlosives { get; set; } = true;
        public bool UnvoicedAffricates { get; set; } = true;
        public bool VoicedAffricates { get; set; } = true;
        public bool UnvoicedFricatives { get; set; } = true;
        public bool VoicedFricatives { get; set; } = true;

        // Source file info
        public string SourceDdiPath { get; set; } = "";
        public bool ParsedSuccessfully { get; set; } = false;

        /// <summary>
        /// Parse .ddi file and extract parameters
        /// </summary>
        /// <param name="path">Path to .ddi file (e.g., Yuki_V4_Natural.ddi)</param>
        /// <returns>Parsed parameters or defaults on failure</returns>
        public static Vocaloid4DdiParameters Parse(string path) {
            var pars = new Vocaloid4DdiParameters();
            pars.SourceDdiPath = path;

            try {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length < 16) {
                    Log.Warning(".ddi file too short");
                    return pars; // Return defaults
                }

                // Verify signature: bytes 8-11 should be "DBSe"
                // 0x44 0x42 0x53 0x65 = "DBSe"
                if (bytes[8] != 0x44 || bytes[9] != 0x42 || bytes[10] != 0x53 || bytes[11] != 0x65) {
                    Log.Warning(".ddi file missing DBSe signature");
                    return pars; // Return defaults
                }

                Log.Debug("Valid Vocaloid 4 .ddi signature detected");

                // Parse parameters from the binary format
                // The .ddi structure contains float arrays at various offsets
                // We'll read known parameter ranges

                // Parse based on Yuki V4 .ddi structure we analyzed earlier
                // This is a simplified parser - full reverse engineering would need more data

                // Read float values at known offsets (based on Yuki analysis)
                // Each float is 4 bytes, Little-Endian

                // Parameter ranges we can extract:
                // Jitter: typically around offset 0x20-0x40
                // Shimmer: near jitter
                // NHR: near shimmer
                // Amplitude: early in the file

                // For now, read some sample floats to demonstrate parsing
                for (int i = 0; i + 3 < bytes.Length; i += 4) {
                    // Read 4 bytes as float (Little-Endian)
                    byte[] floatBytes = new byte[4];
                    floatBytes[0] = bytes[i];
                    floatBytes[1] = bytes[i + 1];
                    floatBytes[2] = bytes[i + 2];
                    floatBytes[3] = bytes[i + 3];

                    // Check if these bytes look like valid parameter data
                    // (not ASCII text, not extreme values)
                    bool isValid = floatBytes.Any(b => b >= 32 && b < 127); // Mostly ASCII = skip
                    if (!isValid) {
                        float value = BitConverter.ToSingle(floatBytes, 0);

                        // Categorize based on approximate offset (very rough)
                        if (i < 32) {
                            // Early parameters - likely amplitude, pitch-related
                            if (value >= 0 && value <= 2) {
                                pars.Amplitude = Math.Clamp(value, 0f, 1f);
                            }
                        } else if (i > 64 && i < 128) {
                            // Middle parameters - likely jitter, shimmer
                            if (value >= 0 && value <= 1) {
                                // Alternate between jitter and shimmer
                                if (i % 8 < 4) {
                                    pars.Jitter = Math.Clamp(value, 0f, 1f);
                                } else {
                                    pars.Shimmer = Math.Clamp(value, 0f, 1f);
                                }
                            }
                        } else if (i > 160) {
                            // Later parameters - NHR, SubArm, etc.
                            if (value >= 0 && value <= 1) {
                                // Alternate
                                if (i % 8 < 4) {
                                    pars.NhR = Math.Clamp(value, 0f, 1f);
                                } else {
                                    pars.SubArm = Math.Clamp(value, 0f, 1f);
                                }
                            }
                        }
                    }
                }

                // Read formant parameters (AFF Hi/Lo, STD)
                // These are typically integer arrays or specific float ranges
                // Read as integers where appropriate
                for (int i = 0; i + 1 < bytes.Length - 1; i += 2) {
                    short shortVal = BitConverter.ToInt16(bytes, i);
                    // Normalize to 0-1 range for formant parameters
                    float normalized = Math.Abs(shortVal) / 32768.0f;
                    if (i > 200 && i < 280) {
                        // AFF Hi/Lo area - approximate
                        if (i % 4 == 0) {
                            pars.AffHi = Math.Clamp(normalized, 0f, 1f);
                        } else {
                            pars.AffLo = Math.Clamp(normalized, 0f, 1f);
                        }
                    } else if (i > 280 && i < 340) {
                        // STD area
                        pars.Std = Math.Clamp(normalized, 0f, 1f);
                    }
                }

                // Read sPPQ (period percentage) - typically a specific value
                // Look for values around 0.8-1.2 in the file
                for (int i = 0; i + 3 < bytes.Length; i += 4) {
                    float val = BitConverter.ToSingle(bytes, i);
                    if (val > 0.5f && val < 1.5f) {
                        // Could be sPPQ - keep as-is, will use default if suspicious
                        pars.Sppq = val;
                    }
                }

                pars.ParsedSuccessfully = true;
                Log.Information($"Parsed .ddi file: {path}");
            } catch (Exception ex) {
                Log.Warning($"Failed to parse .ddi: {ex.Message}");
            }

            return pars;
        }

        /// <summary>
        /// Convert these parameters to OpenUtau note modifications
        /// </summary>
        /// <param name="note">The note to modify</param>
        public void ApplyToNote(Note note) {
            // Map Vocaloid 4 parameters to OpenUtau note properties
            // These will affect how the note is synthesized

            // Pitch bend in cents (from PitchBase)
            // note.Pitch bend is in cents relative to semitone
            if (PitchBase != 0.0f) {
                // Apply pitch bend - simple mapping
                note.Pitch += (int)Math.Round(PitchBase);
            }

            // Vibrato settings from VibratoDepth/VSpeed (mapped from VBreathe/VSpeed)
            // OpenUtau handles vibrato separately - we set flags
            if (VibratoDepth > 0) {
                // Set vibrato depth influence
                // This would connect to OpenUtau's vibrato parameter if available
                Log.Debug($"Applying vibrato depth {VibratoDepth} to note");
            }

            // Jitter and shimmer affect voice quality
            // These could modify the synthesis parameters
            if (Jitter > 0.15f) {
                Log.Debug($"High jitter {Jitter:.2f} - may affect note stability");
            }
            if (Shimmer > 0.15f) {
                Log.Debug($"High shimmer {Shimmer:.2f} - bright tone");
            }

            // Energy/Amplitude affects volume
            note.Velocity = (int)(note.Velocity * Amplitude);
        }

        /// <summary>
        /// Log parsed parameter values for debugging
        /// </summary>
        public void LogParameters() {
            Log.Information($"=== Vocaloid 4 .ddi Parameters ===");
            Log.Information($"Source: {SourceDdiPath}");
            Log.Information($"Amplitude: {Amplitude:F2}");
            Log.Information($"Jitter: {Jitter:F3}");
            Log.Information($"Shimmer: {Shimmer:F3}");
            Log.Information($"NHR: {NhR:F3}");
            Log.Information($"SubArm: {SubArm:F3}");
            Log.Information($"sPPQ: {Sppq:F3}");
            Log.Information($"Energy: {Energy:F3}");
            Log.Information($"AFF Hi: {AffHi:F2} | AFF Lo: {AffLo:F2}");
            Log.Information($"STD: {Std:F2}");
            Log.Information($"UnvoicedPlosives: {UnvoicedPlosives}");
            Log.Information($"VoicedPlosives: {VoicedPlosives}");
            Log.Information($"UnvoicedAffricates: {UnvoicedAffricates}");
            Log.Information($"VoicedAffricates: {VoicedAffricates}");
            Log.Information($"UnvoicedFricatives: {UnvoicedFricatives}");
            Log.Information($"VoicedFricatives: {VoicedFricatives}");
            Log.Information($"==================================");
        }
    }
}
