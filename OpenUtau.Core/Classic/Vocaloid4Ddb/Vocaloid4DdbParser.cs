using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtaire.Core.Classic.Vocaloid4Ddb {
    /// <summary>
    /// Parser for Vocaloid 4 .ddb voice database files.
    /// .ddb contains the main voice data repository (~366MB for Yuki V4).
    /// </summary>
    public class Vocaloid4DdbParser {
        // Ddb file signature: "FRM28-"
        public const string DdbSignature = "FRM28-";

        /// <summary>
        /// Parse .ddb file and extract basic parameters and signature verification.
        /// </summary>
        /// <param name="path">Path to .ddb file</param>
        /// <returns>DdbParseResult containing signature verification and basic file info</returns>
        public static DdbParseResult Parse(string path) {
            var result = new DdbParseResult();

            try {
                var bytes = File.ReadAllBytes(path);
                result.FileSize = bytes.Length;

                // Verify signature at offset 0
                // .ddb format: "FRM28-" at offset 0
                if (bytes.Length >= 6) {
                    result.Signature = new string(bytes[0..6].Cast<char>().ToArray());
                    result.SignatureValid = result.Signature == DdbSignature;
                    if (result.SignatureValid) {
                        Log.Information($"Valid Vocaloid 4 .ddb signature detected: {result.Signature}");
                    } else {
                        Log.Warning($"Expected .ddb signature 'FRM28-', got '{result.Signature}'");
                    }
                }

                // Basic file size analysis
                // Yuki V4 .ddb is ~366MB, others may vary
                if (bytes.Length > 100_000_000) {
                    Log.Information($"Large .ddb file detected: {bytes.Length / 1_000_000:F1}MB");
                }

                // Simple parameter scanning for voice-related float values
                // Scan for float values in the 0.0-2.0 range that could be voice parameters
                int validFloatCount = 0;
                float amplitudeSum = 0f;

                // Scan in chunks to avoid extremely long processing times
                int scanStep = Math.Max(1, bytes.Length / 10000); // Scan ~10k floats max
                for (int i = 0; i + 3 < bytes.Length && i < scanStep * 4; i += scanStep * 4) {
                    try {
                        float value = BitConverter.ToSingle(bytes, i);
                        // Filter reasonable voice parameter values (0.0 - 2.0 range)
                        if (value >= 0.0f && value <= 2.0f && !float.IsNaN(value) && !float.IsInfinity(value)) {
                            amplitudeSum += value;
                            validFloatCount++;
                        }
                    } catch { }
                }

                if (validFloatCount > 0) {
                    result.AverageAmplitude = amplitudeSum / validFloatCount;
                }

                result.ParsedSuccessfully = result.SignatureValid;
            } catch (Exception ex) {
                Log.Warning($"Failed to parse .ddb file: {ex.Message}");
            }

            return result;
        }
    }

    /// <summary>
    /// Result class from .ddb parsing
    /// </summary>
    public class DdbParseResult {
        /// <summary>
        /// .ddb file signature (e.g., "FRM28-")
        /// </summary>
        public string Signature { get; set; } = "";

        /// <summary>
        /// Whether the signature is valid ("FRM28-")
        /// </summary>
        public bool SignatureValid { get; set; } = false;

        /// <summary>
        /// File size in bytes
        /// </summary>
        public long FileSize { get; set; }

        /// <summary>
        /// Average amplitude parameter extracted from .ddb (0.0-2.0 range)
        /// </summary>
        public float AverageAmplitude { get; set; } = 0.8f;

        /// <summary>
        /// Whether parsing completed successfully
        /// </summary>
        public bool ParsedSuccessfully { get; set; } = false;
    }
}
