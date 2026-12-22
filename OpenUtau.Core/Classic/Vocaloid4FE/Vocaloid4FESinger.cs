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
    /// Vocaloid 4 FE voicebank singer implementation.
    /// Parses .ddi, .ddb, and .vvd voicebank files for Vocaloid 4 FE.
    /// </summary>
    class Vocaloid4FESinger : USinger {
        // Voice parameters extracted from .ddi file
        public float Pitch { get; set; } = 0.5f;
        public float Amplitude { get; set; } = 0.8f;
        public float Jitter { get; set; } = 0.1f;
        public float Shimmer { get; set; } = 0.1f;
        public float NHR { get; set; } = 0.0f;
        public float SubArm { get; set; } = 0.0f;
        public float sPPQ { get; set; } = 1.0f;
        public float Energy { get; set; } = 1.0f;

        // Phoneme-related parameters
        public float AFFHi { get; set; } = 0.5f;
        public float AFFLo { get; set; } = 0.5f;
        public float STD { get; set; } = 0.5f;

        // Phoneme categories (from .ddi)
        public bool UnvoicedPlosives { get; set; } = true;
        public bool VoicedPlosives { get; set; } = true;
        public bool UnvoicedAffricates { get; set; } = true;
        public bool VoicedAffricates { get; set; } = true;
        public bool UnvoicedFricatives { get; set; } = true;
        public bool VoicedFricatives { get; set; } = true;

        // Voicebank metadata
        public string DdbPath { get; set; }
        public string DdiPath { get; set; }
        public string VvdPath { get; set; }

        public Vocaloid4FESinger(Voicebank voicebank) {
            // Store file paths
            DdbPath = voicebank.BasePath;
            DdiPath = Path.Combine(voicebank.BasePath, "Yuki_V4_FE_Natural.ddi");
            VvdPath = Path.Combine(voicebank.BasePath, "Yuki_V4_FE_Natural.vvd");
            // TODO: Load voicebank parameters from .ddi and .ddb files
        }

        public override IList<string> Errors { get; set; }

        public override void FreeMemory() {
            Log.Information($"Freeing memory for Vocaloid 4 FE singer {Id}");
        }
    }
}
