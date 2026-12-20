using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Classic.Vocaloid {
    class VocaloidSinger : USinger {
        public VocaloidSinger(Voicebank voicebank) {
            // Load voicebank metadata
            var charFile = Path.Combine(voicebank.BasePath, "character.yaml");
            if (File.Exists(charFile)) {
                // Parse minimal info from character.yaml
                var content = File.ReadAllText(charFile);
                // Try to extract voice name and author
                // Vocaloid 4 character.yaml typically has: name, author, etc.
                Name = ExtractString(content, "name");
                Author = ExtractString(content, "author");
            } else {
                // Fallback to voicebank name
                Name = voicebank.Name;
                Author = "Vocaloid 4";
            }

            // Load oto.ini for additional info
            var otoFile = Path.Combine(voicebank.BasePath, "oto.ini");
            if (File.Exists(otoFile)) {
                // Parse oto entries if needed
            }

            Id = voicebank.Id;
            SingerType = USingerType.Vocaloid;
            BasePath = voicebank.BasePath;
            Voice = "Vocaloid 4";
            Location = voicebank.Location;
            Web = voicebank.Web; // may be null
            Version = voicebank.Version;
            OtherInfo = "Vocaloid 4 voicebank";
            Portrait = voicebank.Portrait;
            PortraitOpacity = voicebank.PortraitOpacity;
            PortraitHeight = voicebank.PortraitHeight;

            // Initialize errors collection
            errors = new List<string>();
        }

        private static string ExtractString(string content, string key) {
            // Simple YAML key extraction for Vocaloid 4 character.yaml
            var lines = content.Split('\n');
            foreach (var line in lines) {
                var trimmed = line.Trim();
                if (trimmed.StartsWith(key + ":")) {
                    var value = trimmed.Substring(key.Length + 1).Trim();
                    // Remove quotes if present
                    if (value.StartsWith("\"") && value.EndsWith("\"")) {
                        value = value.Substring(1, value.Length - 2);
                    }
                    return value;
                }
            }
            return null;
        }

        public override IList<string> Errors { get; set; }

        public override void FreeMemory() {
            Log.Information($"Freeing memory for Vocaloid singer {Id}");
        }
    }
}
