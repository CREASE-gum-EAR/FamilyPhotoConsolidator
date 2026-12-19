using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PhotoConsolidator.Core;

/// <summary>ExifTool and FFmpeg, bundled in the "tools" folder beside the app.</summary>
public static class Tools
{
    static readonly string Root = Path.Combine(AppContext.BaseDirectory, "tools");
    static string Exif => Path.Combine(Root, "exiftool", "exiftool.exe");
    static string Ff(string name) => Path.Combine(Root, "ffmpeg", name + ".exe");

    public static bool HasExifTool => File.Exists(Exif);
    public static bool HasFfmpeg => File.Exists(Ff("ffmpeg")) && File.Exists(Ff("ffprobe"));

    static readonly Lazy<ExifTool> _exif = new(() => new ExifTool(Exif, Path.Combine(Root, "fpc.config")));
    public static ExifTool ExifTool => HasExifTool ? _exif.Value : throw new InvalidOperationException("ExifTool is missing from the app's tools folder.");

    /// <summary>For output that is picture data rather than text.</summary>
    internal static (int Code, byte[] Output) RunBinary(string tool, IEnumerable<string> args, CancellationToken ct)
    {
        using var data = new MemoryStream();
        var (code, _, _) = Run(tool, args, ct, s => s.CopyTo(data));
        return (code, data.ToArray());
    }

    /// <summary>Runs FFmpeg or FFprobe and returns its output. Arguments are passed as they are, never through a shell.</summary>
    internal static (int Code, string Output, string Errors) Run(string tool, IEnumerable<string> args, CancellationToken ct, Action<Stream>? binary = null)
    {
        if (!HasFfmpeg) throw new InvalidOperationException("FFmpeg is missing from the app's tools folder.");
        var info = new ProcessStartInfo(Ff(tool)) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        ChildProcesses.Adopt(p);
        p.StandardInput.Close();
        using var stop = ct.Register(() => { try { p.Kill(); } catch (InvalidOperationException) { } });
        var (o, e) = (binary is null ? p.StandardOutput.ReadToEndAsync(CancellationToken.None) : Task.Run(() => { binary(p.StandardOutput.BaseStream); return ""; }), p.StandardError.ReadToEndAsync(CancellationToken.None));
        Task.WaitAll([o, e], CancellationToken.None);
        p.WaitForExit();
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, o.Result, e.Result);
    }
}

/// <summary>Makes Windows end our helper programs if the app itself crashes or is closed.</summary>
static class ChildProcesses
{
    static readonly IntPtr Job = Create();

    static IntPtr Create()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var info = new Limits { Flags = 0x2000 }; // kill when the job's last handle closes
        SetInformationJobObject(job, 9, ref info, Marshal.SizeOf<Limits>());
        return job;
    }

    public static void Adopt(Process p) { try { AssignProcessToJobObject(Job, p.Handle); } catch (InvalidOperationException) { } }

    [StructLayout(LayoutKind.Sequential)]
    struct Limits
    {
        public long ProcessTime, JobTime; public uint Flags; public UIntPtr MinSet, MaxSet; public uint ActiveProcesses; public UIntPtr Affinity; public uint Priority, Scheduling;
        public ulong Io1, Io2, Io3, Io4, Io5, Io6; public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr security, string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int kind, ref Limits info, int size);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}

/// <summary>One ExifTool process kept open, because starting it anew for every photo would be slow.</summary>
public sealed class ExifTool(string exe, string config)
{
    readonly object _lock = new();
    Process? _p;
    readonly StringBuilder _errors = new();
    readonly AutoResetEvent _errorsDone = new(false);
    int _n;

    Process Start()
    {
        if (_p is { HasExited: false }) return _p;
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(exe) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8 };
        foreach (var a in new[] { "-config", config, "-stay_open", "True", "-@", "-", "-common_args", "-charset", "filename=UTF8" }) info.ArgumentList.Add(a);
        _p = Process.Start(info)!;
        ChildProcesses.Adopt(_p);
        _p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) { _errorsDone.Set(); return; }
            if (e.Data.StartsWith("{err", StringComparison.Ordinal)) _errorsDone.Set(); else lock (_errors) _errors.AppendLine(e.Data);
        };
        _p.BeginErrorReadLine();
        return _p;
    }

    /// <summary>One argument per line; line breaks inside a value are escaped so they can never become a new argument.</summary>
    static string Line(string a) => a.AsSpan().IndexOfAny('\n', '\r') < 0 ? a
        : "#[CSTR]" + a.Replace("\\", "\\\\").Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\\n");

    public (string Output, string Errors) Execute(IEnumerable<string> args, CancellationToken ct = default)
    {
        lock (_lock)
        {
            ct.ThrowIfCancellationRequested();
            var p = Start();
            int n = ++_n;
            lock (_errors) _errors.Clear();
            _errorsDone.Reset();
            using var stop = ct.Register(() => { try { p.Kill(); } catch (InvalidOperationException) { } });
            try
            {
                foreach (var a in args) p.StandardInput.WriteLine(Line(a));
                p.StandardInput.WriteLine("-echo4");
                p.StandardInput.WriteLine($"{{err{n}}}");
                p.StandardInput.WriteLine($"-execute{n}");
                p.StandardInput.Flush();
                var o = new StringBuilder();
                while (true)
                {
                    var line = p.StandardOutput.ReadLine();
                    if (line is null) { ct.ThrowIfCancellationRequested(); throw new IOException("ExifTool stopped unexpectedly."); }
                    if (line == $"{{ready{n}}}") break;
                    o.AppendLine(line);
                }
                _errorsDone.WaitOne(5000);
                lock (_errors) return (o.ToString(), _errors.ToString().Trim());
            }
            catch (IOException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }
    }

    HashSet<string>? _writable;
    /// <summary>Names of all tags ExifTool can write, without their group.</summary>
    public HashSet<string> Writable => _writable ??= Execute(["-listw"]).Output.Split(['\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    static readonly string[] ReadArgs =
        ["-j", "-G1", "-n", "-q", "-EXIF:all", "-XMP:all", "-IPTC:all", "-QuickTime:all", "-RIFF:all", "-H264:all", "-ASF:all", "-Matroska:all", "-MPEG:all", "-M2TS:all", "-File:all", "-Composite:GPSLatitude", "-Composite:GPSLongitude", "-Composite:Duration", "-Composite:ImageSize", "-Composite:Rotation"];

    /// <summary>Reads the tags of many files at once. Files that cannot be read are simply missing from the result.</summary>
    public Dictionary<string, TagState> Read(IReadOnlyCollection<string> paths, CancellationToken ct = default)
    {
        var result = new Dictionary<string, TagState>(StringComparer.OrdinalIgnoreCase);
        var asked = paths.DistinctBy(Path.GetFullPath, StringComparer.OrdinalIgnoreCase).ToDictionary(Path.GetFullPath, p => p, StringComparer.OrdinalIgnoreCase);
        foreach (var part in paths.Chunk(100))
        {
            // Camcorder files keep the recording date inside the video stream.
            bool embedded = part.Any(f => Path.GetExtension(f).ToLowerInvariant() is ".mts" or ".m2ts");
            var (json, _) = Execute([.. ReadArgs, .. embedded ? ["-ee"] : Array.Empty<string>(), .. part], ct);
            if (json.IndexOf('[') is var at && at < 0) continue;
            using var doc = JsonDocument.Parse(json[at..]);
            foreach (var f in doc.RootElement.EnumerateArray())
            {
                var t = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in f.EnumerateObject())
                    t[p.Name] = p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray().Select(Text).ToArray() : [Text(p.Value)];
                if (t.TryGetValue("SourceFile", out var src)) { var full = Path.GetFullPath(src[0]); result[asked.GetValueOrDefault(full, full)] = new TagState(t); }
            }
        }
        return result;
        static string Text(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText();
    }

    /// <summary>Writes an edited copy. The original is only read.</summary>
    public string Write(string source, string dest, IEnumerable<string> args, CancellationToken ct = default)
    {
        // ExifTool gives a percent sign in an output name a special meaning that cannot be turned off,
        // so in such folders the copy is made here and edited afterwards.
        bool percent = dest.Contains('%');
        if (percent) { File.Copy(source, dest); File.SetAttributes(dest, FileAttributes.Normal); }
        var list = args.ToList();
        var (o, e) = Run(list);
        // Some cameras leave small faults in a file, such as a thumbnail entry that overlaps another.
        // ExifTool then refuses to write unless told to ignore minor problems. In that case it is
        // tried once more that way, and every tag that was not edited is compared afterwards.
        if (!Written(o) && OnlyMinor(e))
        {
            if (percent) { File.Delete(dest); File.Copy(source, dest); File.SetAttributes(dest, FileAttributes.Normal); }
            (o, e) = Run(["-m", .. list]);
            if (Written(o)) CheckKept(source, dest, list, ct);
        }
        if (!Written(o)) { if (percent) File.Delete(dest); throw new IOException("The tags could not be written: " + First(e, o)); }
        return e;

        (string, string) Run(List<string> a) => Execute(percent ? [.. a, "-overwrite_original", dest] : [.. a, "-o", dest, source], ct);
        bool Written(string output) => percent ? output.Contains("1 image files updated") : File.Exists(dest);
    }

    /// <summary>True when every error ExifTool gave is one it calls minor.</summary>
    static bool OnlyMinor(string errors)
    {
        var lines = errors.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Error:", StringComparison.Ordinal)).ToList();
        return lines.Count > 0 && lines.All(l => l.StartsWith("Error: [minor]", StringComparison.Ordinal));
    }

    /// <summary>Tags whose value only records where something sits in the file, or that ExifTool updates by itself.</summary>
    static bool Layout(string name) => name.EndsWith("Offset", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Start", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("ByteCount", StringComparison.OrdinalIgnoreCase) || name.EndsWith("ByteCounts", StringComparison.OrdinalIgnoreCase)
        || name is "CurrentIPTCDigest" or "IPTCDigest" or "XMPToolkit" or "GPSVersionID";

    /// <summary>The names of the tags an edit writes, without their group.</summary>
    internal static HashSet<string> EditedNames(IEnumerable<string> args)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in args)
        {
            if (!a.StartsWith('-') || a.IndexOf('=') is var eq && eq < 0) continue;
            var name = a[1..eq].TrimEnd('+', '-', '<');
            name = name[(name.LastIndexOf(':') + 1)..];
            names.Add(name);
            if (name.StartsWith("GPS", StringComparison.OrdinalIgnoreCase)) { names.Add(name + "Ref"); names.Add("GPSPosition"); }
        }
        return names;
    }

    /// <summary>Makes sure that every tag the edit did not touch is still there with the same value.</summary>
    void CheckKept(string source, string dest, List<string> args, CancellationToken ct)
    {
        var edited = EditedNames(args);
        Dictionary<string, string> Dump(string f)
        {
            var (json, _) = Execute(["-j", "-a", "-G1", "-n", "-x", "System:all", "-x", "File:all", "-x", "ExifTool:all", "-x", "Composite:all", f], ct);
            var r = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (json.IndexOf('[') is var at && at < 0) return r;
            using var doc = JsonDocument.Parse(json[at..]);
            foreach (var p in doc.RootElement[0].EnumerateObject())
                if (p.Name != "SourceFile" && !Layout(p.Name[(p.Name.IndexOf(':') + 1)..])) r[p.Name] = p.Value.GetRawText();
            return r;
        }
        var before = Dump(source); var after = Dump(dest);
        var lost = before.Where(b => !edited.Contains(b.Key[(b.Key.IndexOf(':') + 1)..]) && (!after.TryGetValue(b.Key, out var v) || v != b.Value)).Select(b => b.Key).ToList();
        if (lost.Count == 0) return;
        try { File.Delete(dest); } catch (IOException) { }
        throw new IOException($"The tags could only be written by changing other tags ({string.Join(", ", lost.Take(5))}), so the file was left as it is.");
    }

    public void CreateSidecar(string dest, IEnumerable<string> args, CancellationToken ct = default)
    {
        bool percent = dest.Contains('%');
        var to = percent ? Path.Combine(Path.GetTempPath(), $"fpc-{Guid.NewGuid():N}.xmp") : dest;
        var (o, e) = Execute([.. args, "-o", to], ct);
        if (percent && File.Exists(to)) { File.Copy(to, dest); File.Delete(to); }
        if (!File.Exists(dest)) throw new IOException("The sidecar could not be written: " + First(e, o));
    }

    /// <summary>The line that explains a failure: an error rather than a warning, without the file path ExifTool adds.</summary>
    static string First(string a, string b)
    {
        var lines = (a.Length > 0 ? a : b).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var line = lines.FirstOrDefault(l => l.StartsWith("Error:", StringComparison.Ordinal)) ?? lines.FirstOrDefault() ?? "";
        if (line.LastIndexOf(" - ", StringComparison.Ordinal) is var dash && dash > 0) line = line[..dash];
        return line.Replace("Error: ", "").Replace("Warning: ", "").Replace("[minor] ", "");
    }

    /// <summary>Hash of the picture or media data alone, for formats the app cannot take apart itself.</summary>
    public string? DataHash(string path, CancellationToken ct = default)
    {
        var (o, _) = Execute(["-api", "ImageHashType=SHA256", "-s3", "-ImageDataHash", path], ct);
        o = o.Trim();
        return o.Length == 64 ? o : null;
    }
}

public enum TagField { Taken, Title, Caption, Keywords, Rating, Artist, Copyright, Make, Model, Gps }

/// <summary>The tags found in one file, whichever of the competing standards they are stored in.</summary>
public sealed class TagState(Dictionary<string, string[]> tags)
{
    public static readonly TagState Empty = new([]);

    public bool Has(string prefix) => tags.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    public string? One(params string[] names)
    {
        foreach (var n in names)
            if (tags.TryGetValue(n, out var v) && v.Length > 0 && !string.IsNullOrWhiteSpace(v[0])) return v[0].Trim();
        return null;
    }
    /// <summary>First match whatever group it is in, such as a frame rate in any track.</summary>
    public string? Any(string tag) => tags.FirstOrDefault(t => t.Key.EndsWith(":" + tag, StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();
    public double? Number(params string[] names) => double.TryParse(One(names), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    public string[] Keywords =>
        (tags.GetValueOrDefault("XMP-dc:Subject") ?? []).Concat(tags.GetValueOrDefault("IPTC:Keywords") ?? [])
        .Concat((One("IFD0:XPKeywords") ?? "").Split(';')).Select(k => k.Trim()).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public (double Lat, double Lon)? Gps =>
        Number("Composite:GPSLatitude", "XMP-exif:GPSLatitude") is { } la && Number("Composite:GPSLongitude", "XMP-exif:GPSLongitude") is { } lo ? (la, lo) : null;

    public string? Value(TagField f) => f switch
    {
        TagField.Title => One("XMP-dc:Title", "ItemList:Title", "IFD0:XPTitle", "IPTC:ObjectName", "RIFF:Title"),
        TagField.Caption => One("XMP-dc:Description", "ItemList:Description", "IFD0:ImageDescription", "IPTC:Caption-Abstract"),
        TagField.Artist => One("IFD0:Artist", "XMP-dc:Creator", "ItemList:Artist", "IPTC:By-line"),
        TagField.Copyright => One("IFD0:Copyright", "XMP-dc:Rights", "ItemList:Copyright", "IPTC:CopyrightNotice"),
        TagField.Make => One("IFD0:Make", "Keys:Make", "UserData:Make", "H264:Make", "XMP-tiff:Make"),
        TagField.Model => One("IFD0:Model", "Keys:Model", "UserData:Model", "H264:Model", "XMP-tiff:Model"),
        TagField.Rating => Number("XMP-xmp:Rating", "IFD0:Rating") is { } r && r is > 0 and <= 5 ? ((int)r).ToString(CultureInfo.InvariantCulture) : null,
        TagField.Keywords => Keywords.Length == 0 ? null : string.Join("; ", Keywords),
        TagField.Gps => Gps is { } g ? TagMap.GpsText(g.Lat, g.Lon) : null,
        TagField.Taken => (One("ExifIFD:DateTimeOriginal", "Keys:CreationDate", "XMP-exif:DateTimeOriginal", "XMP-photoshop:DateCreated") is { Length: >= 19 } t) ? t[..19] : null,
        _ => null
    };

    /// <summary>Values from a sidecar count as the file's own and win over it.</summary>
    public TagState With(TagState side)
    {
        var all = new Dictionary<string, string[]>(tags, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in side.All) if (k.StartsWith("XMP", StringComparison.OrdinalIgnoreCase)) all[k] = v;
        return new(all);
    }
    internal Dictionary<string, string[]> All => tags;
    /// <summary>One tag by its exact name.</summary>
    public string? Raw(string tag) => tags.TryGetValue(tag, out var v) ? string.Join("; ", v) is { Length: > 0 } s ? s : null : null;
    public List<KeyValuePair<string, string>> Everything => tags.Where(t => t.Key != "SourceFile").OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).Select(t => new KeyValuePair<string, string>(t.Key, string.Join("; ", t.Value))).ToList();
}
