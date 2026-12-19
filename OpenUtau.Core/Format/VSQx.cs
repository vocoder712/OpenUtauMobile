using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Collections.Generic;
using Serilog;

using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    public static class VSQx {
        public const string vsq3NameSpace = @"http://www.yamaha.co.jp/vocaloid/schema/vsq3/";
        public const string vsq4NameSpace = @"http://www.yamaha.co.jp/vocaloid/schema/vsq4/";

        public static UProject Load(string file) {
            XmlDocument vsqx = new XmlDocument();
            vsqx.Load(file);

            XmlNamespaceManager nsmanager = new XmlNamespaceManager(vsqx.NameTable);
            nsmanager.AddNamespace("v3", vsq3NameSpace);
            nsmanager.AddNamespace("v4", vsq4NameSpace);

            XmlNode root;
            string nsPrefix;

            // Detect vsqx version
            if ((root = vsqx.SelectSingleNode("v3:vsq3", nsmanager)) != null) {
                nsPrefix = "v3:";
            } else if ((root = vsqx.SelectSingleNode("v4:vsq4", nsmanager)) != null) {
                nsPrefix = "v4:";
            } else {
                throw new FileFormatException("Unrecognizable VSQx file format.");
            }

            UProject uproject = new UProject();
            Ustx.AddDefaultExpressions(uproject);
            uproject.RegisterExpression(new UExpressionDescriptor("opening", "ope", 0, 100, 100, flag: "ope"));

            string bpmPath = $"{nsPrefix}masterTrack/{nsPrefix}tempo";
            string timeSigPath = $"{nsPrefix}masterTrack/{nsPrefix}timeSig";
            string premeasurePath = $"{nsPrefix}masterTrack/{nsPrefix}preMeasure";
            string resolutionPath = $"{nsPrefix}masterTrack/{nsPrefix}resolution";
            string projectnamePath = $"{nsPrefix}masterTrack/{nsPrefix}seqName";
            string projectcommentPath = $"{nsPrefix}masterTrack/{nsPrefix}comment";
            string trackPath = $"{nsPrefix}vsTrack";
            string tracknamePath = $"{nsPrefix}{(nsPrefix == "v3:" ? "trackName" : "name")}";
            string trackcommentPath = $"{nsPrefix}comment";
            string tracknoPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "vsTrackNo" : "tNo")}";
            string partPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "musicalPart" : "vsPart")}";
            string partnamePath = $"{nsPrefix}{(nsPrefix == "v3:" ? "partName" : "name")}";
            string partcommentPath = $"{nsPrefix}comment";
            string notePath = $"{nsPrefix}note";
            string postickPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "posTick" : "t")}";
            string durtickPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "durTick" : "dur")}";
            string notenumPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "noteNum" : "n")}";
            string velocityPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "velocity" : "v")}";
            string lyricPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "lyric" : "y")}";
            string phonemePath = $"{nsPrefix}{(nsPrefix == "v3:" ? "phnms" : "p")}";
            string playtimePath = $"{nsPrefix}playTime";
            string partstyleattrPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "partStyle" : "pStyle")}/{nsPrefix}{(nsPrefix == "v3:" ? "attr" : "v")}";
            string notestyleattrPath = $"{nsPrefix}{(nsPrefix == "v3:" ? "noteStyle" : "nStyle")}/{nsPrefix}{(nsPrefix == "v3:" ? "attr" : "v")}";
            string vibratoSequencePath = $"{nsPrefix}{(nsPrefix == "v3:" ? "noteStyle" : "nStyle")}/{nsPrefix}{(nsPrefix == "v3:" ? "seqAttr" : "seq")}";

            uproject.timeSignatures.Clear();
            foreach (XmlNode node in root.SelectNodes(timeSigPath, nsmanager)) {
                uproject.timeSignatures.Add(new UTimeSignature {
                    barPosition = Convert.ToInt32(node[nsPrefix == "v3:" ? "posMes" : "m"].InnerText),
                    beatPerBar = Convert.ToInt32(node[nsPrefix == "v3:" ? "nume" : "nu"].InnerText),
                    beatUnit = Convert.ToInt32(node[nsPrefix == "v3:" ? "denomi" : "de"].InnerText),
                });
            }
            uproject.timeSignatures.Sort((lhs, rhs) => lhs.barPosition.CompareTo(rhs.barPosition));
            uproject.timeSignatures[0].barPosition = 0;

            uproject.tempos.Clear();
            foreach (XmlNode node in root.SelectNodes(bpmPath, nsmanager)) {
                uproject.tempos.Add(new UTempo {
                    position = Convert.ToInt32(node[nsPrefix == "v3:" ? "posTick" : "t"].InnerText),
                    bpm = Convert.ToDouble(node[nsPrefix == "v3:" ? "bpm" : "v"].InnerText) / 100,
                });
            }
            uproject.tempos.Sort((lhs, rhs) => lhs.position.CompareTo(rhs.position));
            uproject.tempos[0].position = 0;
            uproject.timeAxis.BuildSegments(uproject);

            int resolution = int.Parse(root.SelectSingleNode(resolutionPath, nsmanager).InnerText);
            if (resolution != uproject.resolution) {
                Log.Error($"Unexpected resolution {resolution}");
            }
            uproject.FilePath = file;
            uproject.name = root.SelectSingleNode(projectnamePath, nsmanager).InnerText;
            uproject.comment = root.SelectSingleNode(projectcommentPath, nsmanager).InnerText;

            int preMeasure = int.Parse(root.SelectSingleNode(premeasurePath, nsmanager).InnerText);
            int partPosTickShift = -preMeasure * uproject.resolution * uproject.timeSignatures[0].beatPerBar * 4 / uproject.timeSignatures[0].beatUnit;

            USinger usinger = USinger.CreateMissing("");

            foreach (XmlNode track in root.SelectNodes(trackPath, nsmanager)) // track
            {
                UTrack utrack = new UTrack(uproject) { Singer = usinger, TrackNo = uproject.tracks.Count };
                uproject.tracks.Add(utrack);

                //utrack.Name = track.SelectSingleNode(tracknamePath, nsmanager).InnerText;
                //utrack.Comment = track.SelectSingleNode(trackcommentPath, nsmanager).InnerText;
                utrack.TrackNo = int.Parse(track.SelectSingleNode(tracknoPath, nsmanager).InnerText);

                foreach (XmlNode part in track.SelectNodes(partPath, nsmanager)) // musical part
                {
                    UVoicePart upart = new UVoicePart();
                    uproject.parts.Add(upart);

                    upart.name = part.SelectSingleNode(partnamePath, nsmanager).InnerText;
                    upart.comment = part.SelectSingleNode(partcommentPath, nsmanager).InnerText;
                    upart.position = int.Parse(part.SelectSingleNode(postickPath, nsmanager).InnerText) + partPosTickShift;
                    upart.Duration = int.Parse(part.SelectSingleNode(playtimePath, nsmanager).InnerText);
                    upart.trackNo = utrack.TrackNo;

                    var dynamics = new SortedDictionary<int, int>();
                    var pitchBends = new SortedDictionary<int, int>();
                    var pitchSensitivities = new SortedDictionary<int, int>();
                    var genders = new SortedDictionary<int, int>();
                    var breathiness = new SortedDictionary<int, int>();
                    var growls = new SortedDictionary<int, int>();
                    var portamento = new SortedDictionary<int, int>();
                    var pitchOffsets = new SortedDictionary<int, double>();
                    foreach (XmlNode ctrlPt in part.SelectNodes($"{nsPrefix}{(nsPrefix == "v3:" ? "mCtrl" : "cc")}", nsmanager)) {
                        var t = int.Parse(ctrlPt.SelectSingleNode($"{nsPrefix}{(nsPrefix == "v3:" ? "posTick" : "t")}", nsmanager).InnerText);
                        var valNode = ctrlPt.SelectSingleNode($"{nsPrefix}{(nsPrefix == "v3:" ? "attr" : "v")}", nsmanager);
                        // type of controller
                        // D: DYN, [0,128), default: 64
                        // S: PBS, [0,24], default: 2.
                        // P: PIT, [-8192,8192), default: 0
                        // Pitch curve is calculated by multiplying PIT with PBS, max/min PIT shifts pitch by {PBS} semitones.
                        var type = valNode.Attributes["id"].Value;
                        var v = int.Parse(valNode.InnerText);
                        if (type == "DYN" || type == "D") {
                            dynamics[t] = v;
                        } else if (type == "PBS" || type == "S") {
                            pitchSensitivities[t] = v;
                        } else if (type == "PIT" || type == "P") {
                            pitchBends[t] = v;
                        } else if (type == "GEN" || type == "G") {
                            genders[t] = v;
                        } else if (type == "BRE" || type == "B") {
                            breathiness[t] = v;
                        } else if (type == "GWL" || type == "W") {
                            growls[t] = v;
                        } else if (type == "POR" || type == "T") {
                            portamento[t] = v;
                        }
                    }
                    ImportHeldCurve(uproject, upart, Ustx.DYN, dynamics, raw => {
                        int offset = raw - 64;
                        return (int)Math.Round(offset < 0 ? offset / 64.0 * 240 : offset / 63.0 * 120);
                    });
                    ImportHeldCurve(uproject, upart, Ustx.GENC, genders,
                        raw => (int)Math.Round((raw - 64) * (raw < 64 ? 100.0 / 64 : 100.0 / 63)));
                    ImportHeldCurve(uproject, upart, Ustx.BREC, breathiness, ToPercent);
                    ImportHeldCurve(uproject, upart, Ustx.GRWC, growls, ToPercent);
                    ImportPitchBends(uproject, upart, pitchBends, pitchSensitivities);
                    var partOpeningNode = part.SelectSingleNode($"{partstyleattrPath}[@id='opening']", nsmanager);
                    int partOpening = partOpeningNode == null ? 127 : int.Parse(partOpeningNode.InnerText);

                    foreach (XmlNode note in part.SelectNodes(notePath, nsmanager)) {
                        UNote unote = uproject.CreateNote();

                        unote.position = int.Parse(note.SelectSingleNode(postickPath, nsmanager).InnerText);
                        unote.duration = int.Parse(note.SelectSingleNode(durtickPath, nsmanager).InnerText);
                        unote.tone = int.Parse(note.SelectSingleNode(notenumPath, nsmanager).InnerText);
                        unote.lyric = note.SelectSingleNode(lyricPath, nsmanager).InnerText;
                        if (unote.lyric == "-") {
                            unote.lyric = "+~";
                        }
                        // 将 VSQX 锁定音素保留为 USTX 音素提示，供所选音素器使用。
                        var phonemeNode = note.SelectSingleNode(phonemePath, nsmanager);
                        if (phonemeNode?.Attributes?["lock"]?.Value == "1" && !string.IsNullOrWhiteSpace(phonemeNode.InnerText)) {
                            unote.lyric += $"[{phonemeNode.InnerText.Trim()}]";
                        }

                        unote.phonemeExpressions.Add(new UExpression(Ustx.VEL) {
                            index = 0,
                            value = (int)Math.Round(int.Parse(note.SelectSingleNode(velocityPath, nsmanager).InnerText) * (100.0 / 64)),
                        });
                        int opening = partOpening;
                        int vibratoLength = 0;
                        int vibratoType = 0;
                        foreach (XmlNode notestyle in note.SelectNodes(notestyleattrPath, nsmanager)) {
                            if (notestyle.Attributes["id"].Value == "accent") {
                                unote.phonemeExpressions.Add(new UExpression(Ustx.ATK) {
                                    index = 0,
                                    value = int.Parse(notestyle.InnerText) * 2,
                                });
                            } else if (notestyle.Attributes["id"].Value == "decay") {
                                unote.phonemeExpressions.Add(new UExpression(Ustx.DEC) {
                                    index = 0,
                                    // V4 default is 50. Translate it to no effect in OU. V4 dec 100 roughly maps to OU 50.
                                    value = Math.Max(0, int.Parse(notestyle.InnerText) - 50),
                                });
                            } else if (notestyle.Attributes["id"].Value == "opening") {
                                opening = int.Parse(notestyle.InnerText);
                            } else if (notestyle.Attributes["id"].Value == "vibLen") {
                                vibratoLength = int.Parse(notestyle.InnerText);
                            } else if (notestyle.Attributes["id"].Value == "vibType") {
                                vibratoType = int.Parse(notestyle.InnerText);
                            }
                        }
                        if (opening != 127) {
                            unote.phonemeExpressions.Add(new UExpression("ope") { index = 0, value = ToPercent(opening) });
                        }
                        if (vibratoType > 0 && vibratoLength > 0) {
                            AddVibrato(uproject.timeAxis, upart.position, unote, vibratoType, vibratoLength,
                                ReadVibratoCurve(note, vibratoSequencePath, "vibDep", nsPrefix, nsmanager, unote),
                                ReadVibratoCurve(note, vibratoSequencePath, "vibRate", nsPrefix, nsmanager, unote),
                                pitchOffsets);
                        }

                        int start = Util.NotePresets.Default.DefaultPortamento.PortamentoStart;
                        int length = Util.NotePresets.Default.DefaultPortamento.PortamentoLength;
                        unote.pitch.data[0].X = start;
                        unote.pitch.data[1].X = start + length;
                        upart.notes.Add(unote);
                    }
                    AddPortamento(uproject.timeAxis, upart, portamento, pitchOffsets);
                    MergePitchOffsets(uproject, upart, pitchOffsets);
                }
            }

            uproject.AfterLoad();
            uproject.ValidateFull();
            return uproject;
        }

        /// <summary>将原始 PIT/PBS 事件折算为音分，并保持事件的 tick 和保持区间。</summary>
        private static void ImportPitchBends(UProject project, UVoicePart part,
                SortedDictionary<int, int> bends, SortedDictionary<int, int> sensitivities) {
            if (bends.Count == 0) {
                return;
            }
            UCurve curve = GetCurve(project, part, Ustx.PITD);
            using var range = sensitivities.GetEnumerator();
            bool hasRange = range.MoveNext();
            int sensitivity = 2;
            int previousTick = -1;
            int previousValue = 0;
            foreach (var (tick, bend) in bends) {
                while (hasRange && range.Current.Key <= tick) {
                    sensitivity = range.Current.Value;
                    hasRange = range.MoveNext();
                }
                int cents = (int)Math.Round(bend == 8191 ? sensitivity * 100 : bend * sensitivity * (100.0 / 8192));
                if (tick - 1 > previousTick) {
                    curve.xs.Add(tick - 1);
                    curve.ys.Add(previousValue);
                }
                curve.xs.Add(tick);
                curve.ys.Add(cents);
                curve.descriptor.min = Math.Min(curve.descriptor.min, cents);
                curve.descriptor.max = Math.Max(curve.descriptor.max, cents);
                previousTick = tick;
                previousValue = cents;
            }
            if (part.Duration > previousTick) {
                curve.xs.Add(part.Duration);
                curve.ys.Add(previousValue);
            }
        }

        private static int ToPercent(int value) => (int)Math.Round(value * (100.0 / 127));

        /// <summary>按原始 tick 导入控制轨，并用相邻点表示每次阶跃。</summary>
        private static void ImportHeldCurve(UProject project, UVoicePart part, string abbr,
                SortedDictionary<int, int> events, Func<int, int> convert) {
            UCurve curve = null;
            int previousTick = -1;
            int previousValue = 0;
            foreach (var (tick, raw) in events) {
                int value = convert(raw);
                if (value == previousValue) {
                    continue;
                }
                curve ??= GetCurve(project, part, abbr);
                if (tick - 1 > previousTick) {
                    curve.xs.Add(tick - 1);
                    curve.ys.Add(previousValue);
                }
                curve.xs.Add(tick);
                curve.ys.Add(value);
                previousTick = tick;
                previousValue = value;
            }
            if (curve != null && part.Duration > previousTick) {
                curve.xs.Add(part.Duration);
                curve.ys.Add(previousValue);
            }
        }

        /// <summary>VSQ3/4 的颤音关键帧以整个音符的归一化位置存放。</summary>
        private static (int Tick, int Value)[] ReadVibratoCurve(XmlNode node, string sequencePath, string id,
                string nsPrefix, XmlNamespaceManager nsmanager, UNote note) {
            bool v3 = nsPrefix == "v3:";
            string element = v3 ? "elem" : "cc";
            string position = v3 ? "posNrm" : "p";
            string value = v3 ? "elv" : "v";
            return [.. node.SelectNodes($"{sequencePath}[@id='{id}']/{nsPrefix}{element}", nsmanager).Cast<XmlNode>()
                .Select(point => (
                    Tick: note.position + (int)Math.Round(int.Parse(point[position].InnerText) * (note.duration / 65536.0)),
                    Value: int.Parse(point[value].InnerText)))
                .OrderBy(point => point.Tick)];
        }

        /// <summary>用四组预设的主周期和振幅在宿主侧近似生成颤音。</summary>
        private static void AddVibrato(TimeAxis axis, int partPosition, UNote note, int preset, int percent,
                (int Tick, int Value)[] depths, (int Tick, int Value)[] rates, SortedDictionary<int, double> offsets) {
            // 在原版默认深度和默认速率下测量四组录音的首个完整周期。
            var (frequency, amplitude) = preset switch {
                >= 5 and <= 8 => (3.538, 239.780),
                >= 9 and <= 12 => (5.083, 107.183),
                >= 13 and <= 16 => (4.655, 38.400),
                _ => (4.667, 63.962),
            };
            int start = note.End - (int)Math.Round(note.duration * (Math.Min(100, percent) / 100.0));
            double beginMs = axis.TickPosToMsPos(partPosition + start);
            double endMs = axis.TickPosToMsPos(partPosition + note.End);
            int depthIndex = 0;
            int rateIndex = 0;
            int depth = 64;
            int rate = 64;
            double previousMs = beginMs;
            double phase = 0;
            for (int tick = start; tick <= note.End; tick++) {
                double ms = axis.TickPosToMsPos(partPosition + tick);
                phase += (ms - previousMs) * .001 * frequency * (rate < 64 ? (rate + 64) / 128.0 : rate / 64.0);
                previousMs = ms;
                while (rateIndex < rates.Length && rates[rateIndex].Tick <= tick) {
                    rate = rates[rateIndex++].Value;
                }
                while (depthIndex < depths.Length && depths[depthIndex].Tick <= tick) {
                    depth = depths[depthIndex++].Value;
                }
                double weight = Math.Min(1, (ms - beginMs) / 350);
                if (preset % 4 == 0 && endMs > beginMs) {
                    weight *= Math.Min(1, (endMs - ms) / ((endMs - beginMs) * .35));
                }
                double cents = tick == note.End ? 0 : Math.Cos(phase * Math.Tau) * amplitude * (depth / 64.0) * weight;
                offsets[tick] = offsets.GetValueOrDefault(tick) + cents;
            }
        }

        /// <summary>将非中性的 POR 转成相对宿主默认滑音的偏移。</summary>
        private static void AddPortamento(TimeAxis axis, UVoicePart part, SortedDictionary<int, int> events,
                SortedDictionary<int, double> offsets) {
            if (events.Count == 0) {
                return;
            }
            using var points = events.GetEnumerator();
            bool next = points.MoveNext();
            int control = 64;
            UNote previous = null;
            foreach (UNote note in part.notes) {
                while (next && points.Current.Key <= note.position) {
                    control = points.Current.Value;
                    next = points.MoveNext();
                }
                if (control != 64 && previous is { } prior && prior.End == note.position && prior.tone != note.tone) {
                    double now = axis.TickPosToMsPos(part.position + note.position);
                    double priorMs = axis.TickPosToMsPos(part.position + prior.position);
                    double endMs = axis.TickPosToMsPos(part.position + note.End);
                    double currentDuration = endMs - now;
                    double release = Math.Min(97.5, (now - priorMs) * .7);
                    double rise = Math.Min(40, currentDuration - Math.Min(97.5, currentDuration * .7));
                    double slider = (int)(control * (127.5 / 127) + .5) / 64.0 - 1;
                    double amount = slider * Math.Abs(slider);
                    double shift = amount >= 0
                        ? Math.Min((release + 100) * 2 * amount, (currentDuration - rise) * .7)
                        : -Math.Min((rise + 100) * -2 * amount, (now - priorMs) * .8);
                    var first = note.pitch.data[0];
                    double left = now + first.X;
                    double right = now + note.pitch.data[1].X;
                    if (right > left) {
                        int from = Math.Max(prior.position, axis.MsPosToTickPos(left + Math.Min(shift, 0)) - part.position - 1);
                        int to = Math.Min(note.End, axis.MsPosToTickPos(right + Math.Max(shift, 0)) - part.position + 1);
                        double interval = (note.tone - prior.tone) * 100.0;
                        for (int tick = from; tick <= to; tick++) {
                            double ms = axis.TickPosToMsPos(part.position + tick);
                            double neutral = MusicMath.InterpolateShape(left, right, 0, interval, Math.Clamp(ms, left, right), first.shape);
                            double shifted = MusicMath.InterpolateShape(left, right, 0, interval, Math.Clamp(ms - shift, left, right), first.shape);
                            offsets[tick] = offsets.GetValueOrDefault(tick) + shifted - neutral;
                        }
                    }
                }
                previous = note;
            }
        }

        /// <summary>合成同一条 PITD，并保留原始 PIT 阶跃的两侧坐标。</summary>
        private static void MergePitchOffsets(UProject project, UVoicePart part, SortedDictionary<int, double> offsets) {
            if (offsets.Count == 0) {
                return;
            }
            UCurve curve = GetCurve(project, part, Ustx.PITD);
            List<int> xs = [.. curve.xs.Union(offsets.Keys).OrderBy(tick => tick)];
            List<int> ys = [.. xs.Select(tick => (int)Math.Round(curve.Sample(tick) + offsets.GetValueOrDefault(tick)))];
            curve.xs = xs;
            curve.ys = ys;
            curve.descriptor.min = Math.Min(curve.descriptor.min, ys.Min());
            curve.descriptor.max = Math.Max(curve.descriptor.max, ys.Max());
        }

        private static UCurve GetCurve(UProject uproject, UVoicePart upart, string abbr) {
            var curve = upart.curves.Find(c => c.abbr == abbr);
            if (curve == null) {
                if (uproject.expressions.TryGetValue(abbr, out var desc)) {
                    curve = new UCurve(desc);
                    upart.curves.Add(curve);
                }
            }
            return curve;
        }
    }
}
