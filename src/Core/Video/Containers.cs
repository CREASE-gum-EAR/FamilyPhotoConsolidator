using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PhotoConsolidator.Core;

/// <param name="Extension">".mp4" or ".mov", or null when neither can hold the video.</param>
public sealed record ContainerChoice(string? Extension, string Why, string[] Streams, string? LeftOut);

/// <summary>Moves video into a container that can hold tags, copying the streams as they are.</summary>
public static class Containers
{
    static readonly HashSet<string> Mp4Video = ["h264", "hevc", "mpeg4", "mpeg2video", "mpeg1video", "av1", "vp9", "vc1"];
    static readonly HashSet<string> MovVideo = [.. Mp4Video, "mjpeg", "dvvideo", "h263", "prores", "cinepak", "svq3"];
    static readonly HashSet<string> Mp4Audio = ["aac", "ac3", "eac3", "mp3", "mp2", "alac", "opus"];
    // IMA ADPCM is the sound of many QuickTime movies from around 2000.
    static bool MovAudio(string c) => c != "opus" && Mp4Audio.Contains(c) || c.StartsWith("pcm_", StringComparison.Ordinal) || c == "adpcm_ima_qt";

    /// <summary>
    /// Old QuickTime movies can store their header compressed (a "cmov" box). No tag writer can change those,
    /// but copying the streams into a new MOV stores the header plainly. Reads only the box headers.
    /// </summary>
    public static bool HasCompressedHeader(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
            var head = new byte[16];
            long at = 0;
            for (int i = 0; i < 64 && at + 8 <= s.Length; i++)
            {
                s.Position = at;
                if (s.Read(head, 0, 16) < 8) return false;
                long size = BinaryPrimitives.ReadUInt32BigEndian(head);
                int header = 8;
                if (size == 1) { size = (long)BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(8)); header = 16; }
                else if (size == 0) size = s.Length - at;
                if (Encoding.ASCII.GetString(head, 4, 4) == "moov")
                {
                    s.Position = at + header;
                    return s.Read(head, 0, 8) == 8 && Encoding.ASCII.GetString(head, 4, 4) == "cmov";
                }
                if (size < header) return false;
                at += size;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    sealed record Stream(int Index, string Type, string Codec, int Bits);

    /// <summary>A DVD can start its sound or subtitles late, so look further into it.</summary>
    static string[] Look(string input) => input.StartsWith("concat:", StringComparison.Ordinal) || input.StartsWith("subfile,", StringComparison.Ordinal) || input.EndsWith(".vob", StringComparison.OrdinalIgnoreCase) ? ["-analyzeduration", "100M", "-probesize", "100M"] : [];

    static (List<Stream> Streams, double? Duration) Probe(string path, CancellationToken ct)
    {
        var (code, o, e) = Tools.Run("ffprobe", ["-v", "error", .. Look(path), "-show_streams", "-show_format", "-of", "json", path], ct);
        if (code != 0) throw new IOException("The video could not be read: " + e.Split('\n')[0].Trim());
        using var d = JsonDocument.Parse(o);
        var list = new List<Stream>();
        foreach (var s in d.RootElement.GetProperty("streams").EnumerateArray())
        {
            string S(string n) => s.TryGetProperty(n, out var v) ? v.ToString() : "";
            if (S("codec_name") == "dvd_nav_packet") continue; // only tells a player which buttons work
            list.Add(new(s.GetProperty("index").GetInt32(), S("codec_type"), S("codec_name"), int.TryParse(S("bits_per_raw_sample"), out var b) && b > 0 ? b : 16));
        }
        double? duration = d.RootElement.TryGetProperty("format", out var f) && f.TryGetProperty("duration", out var du) && double.TryParse(du.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : null;
        return (list, duration);
    }

    public sealed record Measured(double? Seconds, double DotShape, int Width, int Height);

    /// <summary>Real length of a video and the shape of its dots, for formats whose header does not tell.</summary>
    public static Measured? Measure(string path, int film = 0)
    {
        if (!Tools.HasFfmpeg || Dvd.Input(path, film) is not { } input) return null;
        var (code, o, _) = Tools.Run("ffprobe", ["-v", "error", "-show_entries", "format=duration:stream=codec_type,sample_aspect_ratio,width,height", "-of", "json", input], default);
        if (code != 0) return null;
        try
        {
            using var d = JsonDocument.Parse(o);
            double? seconds = d.RootElement.TryGetProperty("format", out var f) && f.TryGetProperty("duration", out var du) && double.TryParse(du.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : null;
            double dot = 1;
            int w = 0, h = 0;
            foreach (var s in d.RootElement.GetProperty("streams").EnumerateArray().Where(s => s.TryGetProperty("codec_type", out var type) && type.GetString() == "video").Take(1))
            {
                if (s.TryGetProperty("width", out var sw) && s.TryGetProperty("height", out var sh)) (w, h) = (sw.GetInt32(), sh.GetInt32());
                if (s.TryGetProperty("sample_aspect_ratio", out var sar) && sar.GetString()?.Split(':') is [var a, var b]
                    && double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var q) && p > 0 && q > 0) dot = p / q;
            }
            return new(seconds, dot, w, h);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException) { return null; }
    }

    /// <param name="film">Which film of a DVD image; 0 for anything else.</param>
    public static ContainerChoice Choose(string path, CancellationToken ct = default, int film = 0)
    {
        List<Stream> all;
        if (Dvd.Input(path, film) is not { } input) return new(null, "No DVD video was found in this disc image", [], null);
        try { all = Probe(input, ct).Streams; }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException) { return new(null, e.Message, [], null); }
        var (video, audio) = (all.Where(s => s.Type == "video").ToList(), all.Where(s => s.Type == "audio").ToList());
        var other = all.Except(video).Except(audio).ToList();
        var names = video.Concat(audio).Select(s => s.Codec).ToArray();
        if (video.Count == 0) return new(null, "No video was found in it", names, null);
        // Camcorders store their date display as a subtitle track that neither container can hold.
        var left = other.Count == 0 ? null : string.Join(", ", other.Select(s => s.Type == "subtitle" ? "subtitle or date-display track" : $"{s.Type} track").Distinct());
        var what = string.Join(" + ", names);
        if (video.All(s => Mp4Video.Contains(s.Codec)) && audio.All(s => Mp4Audio.Contains(s.Codec))) return new(".mp4", $"MP4 can hold {what}", names, left);
        if (video.All(s => MovVideo.Contains(s.Codec)) && audio.All(s => MovAudio(s.Codec))) return new(".mov", $"MOV can hold {what}", names, left);
        return new(null, $"Neither MP4 nor MOV can hold {what}", names, left);
    }

    /// <param name="source">A file, or what <see cref="Dvd.Input"/> gives for the film of a DVD.</param>
    public static void Rewrap(string source, string dest, CancellationToken ct)
    {
        var (streams, _) = Probe(source, ct);
        List<string> args = [ "-v", "error", "-nostdin", "-n", .. Look(source), "-fflags", "+genpts", "-i", source, "-map", "0:v", "-map", "0:a?", "-map_metadata", "0", "-c", "copy" ];
        var audio = streams.Where(s => s.Type == "audio").ToList();
        for (int i = 0; i < audio.Count; i++)
            // Blu-ray PCM only differs in byte order and channel order, so this stores the very same samples.
            if (audio[i].Codec is "pcm_bluray" or "pcm_dvd") args.AddRange([$"-c:a:{i}", audio[i].Bits > 16 ? "pcm_s24le" : "pcm_s16le"]);
        if (Path.GetExtension(source).Equals(".avi", StringComparison.OrdinalIgnoreCase) && streams.Any(s => s.Codec == "mpeg4")) args.AddRange(["-bsf:v", "mpeg4_unpack_bframes"]);
        args.AddRange(["-f", Path.GetExtension(dest).Equals(".mov", StringComparison.OrdinalIgnoreCase) ? "mov" : "mp4", dest]);
        var (code, _, e) = Tools.Run("ffmpeg", args, ct);
        if (code != 0 || !File.Exists(dest)) throw new IOException("The video could not be moved to the new container: " + e.Split('\n')[0].Trim());
    }

    /// <summary>Decodes both files and compares every frame, the sound and the length. Returns what differs, or null.</summary>
    public static string? Compare(string a, string b, CancellationToken ct)
    {
        var (pa, pb) = (Probe(a, ct), Probe(b, ct));
        // A DVD can restart its clock partway, which makes its stated length useless. Every frame and all sound are compared anyway.
        if (Look(a).Length == 0 && pa.Duration is { } da && pb.Duration is { } db && Math.Abs(da - db) > Math.Max(0.25, da * 0.005)) return $"the length differs ({da:F2} and {db:F2} seconds)";
        var (va, vb) = (Hashes(a, "0:v", true, ct), Hashes(b, "0:v", true, ct));
        if (va.Count == 0 || !va.SequenceEqual(vb)) return "the picture differs";
        if (pa.Streams.Count(s => s.Type == "audio") == 0) return pb.Streams.Any(s => s.Type == "audio") ? "the sound differs" : null;
        if (Lead(a, ct) is { } x && Lead(b, ct) is { } y && Math.Abs(x - y) > 0.05) return "the sound no longer fits the picture";
        if (Hashes(a, "0:a", true, ct).SequenceEqual(Hashes(b, "0:a", true, ct))) return null;
        // Some sound formats start with silence that players trim differently; then the stored sound itself must be identical.
        var (sa, sb) = (Hashes(a, "0:a", false, ct), Hashes(b, "0:a", false, ct));
        return sa.Count > 0 && sa.SequenceEqual(sb) ? null : "the sound differs";
    }

    /// <summary>Seconds by which the sound starts before the picture, so that a shift between them is noticed.</summary>
    internal static double? Lead(string path, CancellationToken ct = default)
    {
        double? First(string stream)
        {
            var (code, o, _) = Tools.Run("ffprobe", ["-v", "error", .. Look(path), "-select_streams", stream, "-show_entries", "frame=best_effort_timestamp_time", "-of", "csv=p=0", "-read_intervals", "%+2", path], ct);
            return code == 0 && double.TryParse(o.Split('\n')[0].Trim(' ', ',', '\r'), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : null;
        }
        return First("v:0") - First("a:0");
    }

    static List<string> Hashes(string path, string map, bool decode, CancellationToken ct)
    {
        string[] how = decode ? map == "0:v" ? ["-fps_mode", "passthrough", "-c:v", "rawvideo"] : ["-c:a", "pcm_s32le"] : ["-c", "copy"];
        var (code, o, e) = Tools.Run("ffmpeg", ["-v", "error", "-nostdin", "-noautorotate", .. Look(path), "-i", path, "-map", map, .. how, "-f", "streamhash", "-hash", "sha256", "-"], ct);
        if (code != 0) throw new IOException("The video could not be checked: " + e.Split('\n')[0].Trim());
        return o.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l[0] != '#' && l.Split(',').Length >= 3).Select(l => l.Split(',')[2].Trim()).ToList();
    }
}
