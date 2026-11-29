using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace AIKernel.Providers.Svs;

internal static class MusicScore
{
    internal static List<SvsNote> Parse(string xml, string lyrics, string? id)
    {
        if (string.IsNullOrWhiteSpace(xml) || Encoding.UTF8.GetByteCount(xml) > 524288 || lyrics.Length > 32768)
            throw Invalid("Invalid score or lyrics size.");
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 524288 });
        var root = XElement.Load(reader);
        foreach (var node in root.DescendantsAndSelf()) node.Name = node.Name.LocalName;
        if (root.Name != "score-partwise") throw Invalid("Expected partwise MusicXML.");
        var parts = root.Elements("part").ToArray();
        var vocalIds = root.Element("part-list")?.Elements("score-part")
            .Where(p => string.Equals((string?)p.Element("part-name"), "Vocals", StringComparison.OrdinalIgnoreCase))
            .Select(p => (string?)p.Attribute("id")).ToHashSet();
        var candidates = parts.Where(p => id is not null ? (string?)p.Attribute("id") == id :
            parts.Length == 1 || vocalIds?.Contains((string?)p.Attribute("id")) == true).ToArray();
        if (candidates.Length != 1) throw new SvsException("SVS_PART_UNKNOWN", "Specify one existing monophonic part.");

        var tempos = new SortedDictionary<decimal,double>();
        foreach (var part in parts)
        {
            decimal cursor = 0, divisions = 1;
            foreach (var measure in part.Elements("measure"))
            {
                var furthest = cursor;
                foreach (var e in measure.Elements())
                {
                    if (e.Name == "attributes") divisions = Divisions(e, divisions);
                    var sound = e.Name == "sound" ? e : e.Element("sound");
                    if (sound?.Attribute("tempo") is {} tempo)
                    {
                        var at = cursor + ((decimal?)e.Element("offset") ?? 0) / divisions;
                        var bpm = (double)tempo;
                        if (at < 0 || !double.IsFinite(bpm) || bpm <= 0 || bpm > 1000 ||
                            tempos.TryGetValue(at, out var old) && old != bpm) throw Invalid("Invalid or conflicting tempo.");
                        tempos[at] = bpm;
                    }
                    if (e.Name.LocalName is "note" or "forward" or "backup" && e.Element("chord") is null)
                    {
                        var delta = ((decimal?)e.Element("duration") ?? 0) / divisions;
                        cursor += e.Name == "backup" ? -delta : delta;
                        furthest = Math.Max(furthest, cursor);
                    }
                }
                cursor = furthest;
            }
        }
        tempos.TryAdd(0,120);
        var beats = tempos.Keys.ToArray();
        var bpms = tempos.Values.ToArray();
        var seconds = new double[beats.Length];
        for (int i=1;i<beats.Length;i++)
            seconds[i] = seconds[i-1] + (double)(beats[i]-beats[i-1])*60/bpms[i-1];
        (double Time,double Bpm) Clock(decimal position)
        {
            var i = Array.BinarySearch(beats, position);
            if (i<0) i = ~i-1;
            return (seconds[i] + (double)(position-beats[i])*60/bpms[i],bpms[i]);
        }

        var words = Morae(lyrics);
        var notes = new List<SvsNote>();
        decimal beat = 0, div = 1;
        int? tie = null;
        string? voice = null;
        foreach (var e in candidates[0].Elements("measure").Elements())
        {
            if (e.Name == "attributes") div = Divisions(e,div);
            if (e.Name.LocalName is "backup" or "forward" || e.Element("chord") != null ||
                e.Element("grace") != null || e.Element("unpitched") != null)
                throw new SvsException("SVS_POLYPHONY", "A single pitched voice is required.");
            if (e.Name != "note") continue;
            if ((string?)e.Element("voice") is {} current)
            {
                if (voice is not null && current != voice) throw new SvsException("SVS_POLYPHONY","Multiple voices.");
                voice = current;
            }
            var ticks = (int?)e.Element("duration") ?? 0;
            if (ticks <= 0) throw Invalid("Invalid duration.");
            var start = Clock(beat);
            beat += ticks/div;
            var end = Clock(beat).Time;
            if (end > 600.00001) throw Invalid("Score exceeds 10 minutes.");
            int? pitch = null;
            if (e.Element("rest") == null)
            {
                var p = e.Element("pitch") ?? throw Invalid("Missing pitch.");
                var step = (string?)p.Element("step") switch { "C"=>0,"D"=>2,"E"=>4,"F"=>5,"G"=>7,"A"=>9,"B"=>11,_=>throw Invalid("Invalid pitch.") };
                pitch = checked(12*(1+((int?)p.Element("octave") ?? throw Invalid("Missing octave.")))+step+((int?)p.Element("alter") ?? 0));
                if (pitch is <0 or >127) throw Invalid("Pitch outside MIDI range.");
            }
            var links = e.Elements("tie").Select(t => (string?)t.Attribute("type")).ToArray();
            if (links.Any(k => k is not ("start" or "stop")) || links.Length != 0 && pitch == null) throw Invalid("Invalid tie.");
            if (links.Contains("stop"))
            {
                if (tie is null || tie != pitch) throw Invalid("Unmatched tie.");
                notes[^1] = notes[^1] with { End=end };
            }
            else
            {
                if (tie != null) throw Invalid("Unclosed tie.");
                if (pitch != null && words.Count == 0) throw MoraCount();
                notes.Add(new(start.Time,end,pitch,pitch == null ? null : words.Dequeue(),start.Bpm));
            }
            tie = links.Contains("start") ? pitch : null;
        }
        if (tie != null) throw Invalid("Unclosed tie.");
        if (words.Count != 0 || !notes.Any(n => n.Midi != null)) throw MoraCount();
        return notes;
    }

    private static Queue<string> Morae(string text)
    {
        var words = new List<string>();
        foreach (var ch in text.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsWhiteSpace(ch) || "、。・".Contains(ch)) continue;
            var kana = ch is >= 'ァ' and <= 'ヶ' ? (char)(ch-96) : ch;
            if ("ゃゅょぁぃぅぇぉゎ".Contains(kana) && words.Count>0 && words[^1] is not ("ー" or "ん" or "っ"))
                words[^1] += kana;
            else if (kana is >= 'ぁ' and <= 'ゖ' or 'ー') words.Add(kana.ToString());
            else throw new SvsException("SVS_INVALID_KANA","Lyrics must use kana.");
        }
        return new(words);
    }
    private static decimal Divisions(XElement e,decimal previous)
    {
        var value = (int?)e.Element("divisions") ?? previous;
        return value>0 ? value : throw Invalid("Invalid divisions.");
    }
    private static SvsException Invalid(string message) => new("SVS_INVALID_SCORE",message);
    private static SvsException MoraCount() => new("SVS_MORA_COUNT","The mora count must match the untied pitched notes.");
}
