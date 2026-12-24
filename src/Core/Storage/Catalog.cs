using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PhotoConsolidator.Core;

public enum FolderMark { Collection, Protected }

/// <summary>
/// The app's own database in AppData: cached metadata and hashes, folder marks, ignored duplicates and the operation log.
/// Losing it never affects a photo.
/// </summary>
public sealed class Catalog : IDisposable
{
    public const int SchemaVersion = 10;
    readonly SqliteConnection _db;
    readonly object _lock = new();

    public string FilePath { get; }
    /// <summary>Holds what is needed to bring edited files back exactly.</summary>
    public string UndoFolder => Path.Combine(Path.GetDirectoryName(FilePath)!, "Undo");

    public Catalog(string path)
    {
        FilePath = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
        var version = Convert.ToInt32(Scalar("PRAGMA user_version"));
        if (version > SchemaVersion)
        {
            _db.Dispose();
            throw new InvalidOperationException("This catalog was made by a newer version of the app. Use that version, or a different Windows account.");
        }
        if (version is > 0 and < SchemaVersion)
        {
            Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "Backups"));
            Backup(Path.Combine(Path.GetDirectoryName(path)!, "Backups", $"before-upgrade-from-{version}.db"));
        }
        Exec("""
            CREATE TABLE IF NOT EXISTS file(path TEXT PRIMARY KEY COLLATE NOCASE, size INTEGER, mtime INTEGER, info TEXT, sha TEXT, imagehash TEXT, hashed INTEGER DEFAULT 0, visual TEXT, visualdone INTEGER DEFAULT 0);
            CREATE TABLE IF NOT EXISTS mark(path TEXT COLLATE NOCASE, kind INTEGER, PRIMARY KEY(path, kind));
            CREATE TABLE IF NOT EXISTS ignored(id INTEGER PRIMARY KEY, contents TEXT NOT NULL, label TEXT, added INTEGER);
            CREATE TABLE IF NOT EXISTS op(id INTEGER PRIMARY KEY, title TEXT, started INTEGER, status TEXT, undoes INTEGER);
            CREATE TABLE IF NOT EXISTS step(op INTEGER REFERENCES op(id), seq INTEGER, kind INTEGER, source TEXT, dest TEXT, size INTEGER, mtime INTEGER, overwrite INTEGER, status TEXT, detail TEXT, trash TEXT, PRIMARY KEY(op, seq));
            """);
        if (version < 2)
        {
            Exec("ALTER TABLE step ADD COLUMN payload TEXT");
            Exec("CREATE TABLE IF NOT EXISTS review(id INTEGER PRIMARY KEY, original TEXT, upgraded TEXT, added INTEGER)");
        }
        if (version < 4)
        {
            // Details now include damage, HEIC and TIFF have a picture hash, and videos are compared by their frames.
            Exec("UPDATE file SET info=NULL");
            Exec("UPDATE file SET hashed=0 WHERE path LIKE '%.heic' OR path LIKE '%.heif' OR path LIKE '%.tif' OR path LIKE '%.tiff'");
            Exec("UPDATE file SET visual=NULL, visualdone=0 WHERE " + string.Join(" OR ", FileTypes.VideoTypes.Select(t => $"path LIKE '%{t}'")));
        }
        if (version < 5) Exec("UPDATE file SET info=NULL WHERE " + string.Join(" OR ", FileTypes.VideoTypes.Select(t => $"path LIKE '%{t}'"))); // sizes of turned videos were the wrong way round
        if (version < 6)
        {
            // HEIC pictures were turned twice, photos with the wrong extension had no picture hash, and most photo titles were not read.
            Exec("UPDATE file SET info=NULL");
            Exec("UPDATE file SET visual=NULL, visualdone=0 WHERE path LIKE '%.heic' OR path LIKE '%.heif'");
            Exec("UPDATE file SET hashed=0 WHERE imagehash IS NULL");
        }
        if (version < 8) Exec("UPDATE file SET visual=NULL, visualdone=0 WHERE " + string.Join(" OR ", new[] { ".mpg", ".mpeg", ".mts", ".m2ts" }.Select(t => $"path LIKE '%{t}'"))); // moments were up to half a second late
        if (version < 9) Exec("UPDATE file SET visual=NULL, visualdone=0, info=NULL WHERE path LIKE '%.vob'"); // the parts of a DVD are read as one film
        if (version < 8) Exec("UPDATE file SET info=NULL WHERE " + string.Join(" OR ", FileTypes.VideoTypes.Select(t => $"path LIKE '%{t}'"))); // lengths of WMV and MPG were off, WMV dates were trusted, and cameras that record AVI were not read
        if (version < 10 && Convert.ToInt64(Scalar("SELECT COUNT(*) FROM pragma_table_info('file') WHERE name='piclen'")) == 0) Exec("ALTER TABLE file ADD COLUMN piclen INTEGER"); // picture lengths, so only photos that could match are hashed
        Exec($"PRAGMA user_version={SchemaVersion}");
    }

    public void Dispose() { lock (_lock) _db.Dispose(); }

    void Exec(string sql, params (string, object?)[] args)
    {
        lock (_lock) { using var c = Command(sql, args); c.ExecuteNonQuery(); }
    }

    object? Scalar(string sql, params (string, object?)[] args)
    {
        lock (_lock) { using var c = Command(sql, args); return c.ExecuteScalar(); }
    }

    List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        lock (_lock)
        {
            using var c = Command(sql, args);
            using var r = c.ExecuteReader();
            var list = new List<T>();
            while (r.Read()) list.Add(map(r));
            return list;
        }
    }

    SqliteCommand Command(string sql, (string, object?)[] args)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        foreach (var (n, v) in args) c.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return c;
    }

    static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    // ---- cached file facts ----

    /// <summary>Fills in what is already known, provided size and modified time are unchanged.</summary>
    public (bool Info, bool Hashed, bool Visual) Load(FileRecord f)
    {
        var rows = Query("SELECT info, sha, imagehash, hashed, visual, visualdone, piclen FROM file WHERE path=$p AND size=$s AND mtime=$m",
            r => (Info: Str(r, 0), Sha: Str(r, 1), Img: Str(r, 2), Hashed: r.GetInt32(3) != 0, Vis: Str(r, 4), VisDone: r.GetInt32(5) != 0, Len: r.IsDBNull(6) ? (long?)null : r.GetInt64(6)),
            ("$p", f.Path), ("$s", f.Size), ("$m", f.ModifiedUtc.Ticks));
        if (rows.Count == 0) return default;
        var x = rows[0];
        if (x.Info is not null) f.Info ??= JsonSerializer.Deserialize<MediaInfo>(x.Info);
        f.Sha256 ??= x.Sha;
        f.ImageHash ??= x.Img;
        f.PictureLength ??= x.Len ?? (x.Hashed && x.Img is null ? -1 : null);
        if (x.Vis is not null) f.Visual ??= JsonSerializer.Deserialize<VisualPrint>(x.Vis);
        return (x.Info is not null, x.Hashed, x.VisDone);
    }

    public void Save(FileRecord f, bool hashed, bool visualDone) =>
        Exec("""
            INSERT INTO file(path,size,mtime,info,sha,imagehash,hashed,visual,visualdone,piclen) VALUES($p,$s,$m,$i,$h,$g,$hd,$v,$vd,$l)
            ON CONFLICT(path) DO UPDATE SET
              sha=CASE WHEN size=$s AND mtime=$m THEN COALESCE($h,sha) ELSE $h END,
              imagehash=CASE WHEN size=$s AND mtime=$m THEN COALESCE($g,imagehash) ELSE $g END,
              hashed=CASE WHEN size=$s AND mtime=$m THEN MAX($hd,hashed) ELSE $hd END,
              visual=CASE WHEN size=$s AND mtime=$m THEN COALESCE($v,visual) ELSE $v END,
              visualdone=CASE WHEN size=$s AND mtime=$m THEN MAX($vd,visualdone) ELSE $vd END,
              info=CASE WHEN size=$s AND mtime=$m THEN COALESCE($i,info) ELSE $i END,
              piclen=CASE WHEN size=$s AND mtime=$m THEN COALESCE($l,piclen) ELSE $l END,
              size=$s, mtime=$m
            """,
            ("$p", f.Path), ("$s", f.Size), ("$m", f.ModifiedUtc.Ticks), ("$i", f.Info is null ? null : JsonSerializer.Serialize(f.Info)),
            ("$h", f.Sha256), ("$g", f.ImageHash), ("$hd", hashed ? 1 : 0),
            ("$v", f.Visual is null ? null : JsonSerializer.Serialize(f.Visual)), ("$vd", visualDone ? 1 : 0), ("$l", f.PictureLength));

    // ---- folder marks ----

    public List<(string Path, FolderMark Mark)> Marks() =>
        Query("SELECT path, kind FROM mark ORDER BY path", r => (r.GetString(0), (FolderMark)r.GetInt32(1)));

    public void SetMark(string path, FolderMark mark, bool on)
    {
        path = PathRules.Normalize(path);
        if (!on) { Exec("DELETE FROM mark WHERE path=$p AND kind=$k", ("$p", path), ("$k", (int)mark)); return; }
        if (mark == FolderMark.Collection)
            foreach (var (other, m) in Marks())
                if (m == FolderMark.Collection && !PathRules.Same(other, path) && (PathRules.IsUnder(other, path) || PathRules.IsUnder(path, other)))
                    throw new InvalidOperationException($"Collections cannot be inside one another. \"{other}\" is already a collection.");
        Exec("INSERT OR IGNORE INTO mark(path,kind) VALUES($p,$k)", ("$p", path), ("$k", (int)mark));
    }

    public FolderRules Rules()
    {
        var m = Marks();
        return new FolderRules(m.Where(x => x.Mark == FolderMark.Collection).Select(x => x.Path), m.Where(x => x.Mark == FolderMark.Protected).Select(x => x.Path));
    }

    // ---- ignored duplicates ----

    public sealed record IgnoredEntry(long Id, string[] Contents, string Label, DateTime Added);

    public List<IgnoredEntry> Ignored() =>
        Query("SELECT id, contents, label, added FROM ignored ORDER BY added DESC", r =>
            new IgnoredEntry(r.GetInt64(0), r.GetString(1).Split('|'), Str(r, 2) ?? "", new DateTime(r.GetInt64(3))));

    public void Ignore(IEnumerable<string> contents, string label) =>
        Exec("INSERT INTO ignored(contents,label,added) VALUES($c,$l,$a)",
            ("$c", string.Join('|', contents.Order(StringComparer.Ordinal))), ("$l", label), ("$a", DateTime.Now.Ticks));

    public void StopIgnoring(long id) => Exec("DELETE FROM ignored WHERE id=$i", ("$i", id));

    // ---- operation log ----

    public long BeginOperation(string title, IReadOnlyList<Step> steps, long? undoes)
    {
        lock (_lock)
        {
            using var t = _db.BeginTransaction();
            long id;
            using (var c = Command("INSERT INTO op(title,started,status,undoes) VALUES($t,$s,'running',$u); SELECT last_insert_rowid();",
                [("$t", title), ("$s", DateTime.Now.Ticks), ("$u", undoes)]))
            { c.Transaction = t; id = (long)c.ExecuteScalar()!; }
            foreach (var s in steps)
            {
                using var c = Command("INSERT INTO step(op,seq,kind,source,dest,size,mtime,overwrite,status,trash,payload) VALUES($o,$q,$k,$a,$b,$z,$m,$w,'pending',$t,$y)",
                    [("$o", id), ("$q", s.Seq), ("$k", (int)s.Kind), ("$a", s.Source), ("$b", s.Dest), ("$z", s.Size), ("$m", s.ModifiedUtc.Ticks), ("$w", s.Overwrite ? 1 : 0), ("$t", s.TrashPath), ("$y", s.Payload)]);
                c.Transaction = t;
                c.ExecuteNonQuery();
            }
            t.Commit();
            return id;
        }
    }

    public void UpdateStep(long op, Step s) =>
        Exec("UPDATE step SET status=$s, detail=$d, trash=$t, size=$z, mtime=$m WHERE op=$o AND seq=$q",
            ("$s", s.Status.ToString().ToLowerInvariant()), ("$d", s.Detail), ("$t", s.TrashPath), ("$z", s.Size), ("$m", s.ModifiedUtc.Ticks), ("$o", op), ("$q", s.Seq));

    public void EndOperation(long op, string status) => Exec("UPDATE op SET status=$s WHERE id=$o", ("$s", status), ("$o", op));

    public sealed record OperationEntry(long Id, string Title, DateTime Started, string Status, long? Undoes);

    public List<OperationEntry> Operations(int limit = 200) =>
        Query("SELECT id,title,started,status,undoes FROM op ORDER BY id DESC LIMIT $n",
            r => new OperationEntry(r.GetInt64(0), r.GetString(1), new DateTime(r.GetInt64(2)), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt64(4)), ("$n", limit));

    public List<Step> Steps(long op) =>
        Query("SELECT seq,kind,source,dest,size,mtime,overwrite,status,detail,trash,payload FROM step WHERE op=$o ORDER BY seq", r => new Step
        {
            Seq = r.GetInt32(0), Kind = (StepKind)r.GetInt32(1), Source = Str(r, 2) ?? "", Dest = Str(r, 3), Size = r.GetInt64(4),
            ModifiedUtc = new DateTime(r.GetInt64(5), DateTimeKind.Utc), Overwrite = r.GetInt32(6) != 0,
            Status = Enum.Parse<StepStatus>(r.GetString(7), true), Detail = Str(r, 8), TrashPath = Str(r, 9), Payload = Str(r, 10)
        }, ("$o", op));

    /// <summary>The holding folders that files were ever deleted into, also on drives and shares that are not connected now.</summary>
    public List<string> HoldingFolders() =>
        Query("SELECT DISTINCT trash FROM step WHERE instr(trash, $h) > 0", r => r.GetString(0), ("$h", "\\" + PathRules.HoldingFolderName + "\\"))
            .Select(Trash.HoldingRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public List<string> KeywordsInUse() => Query("SELECT DISTINCT j.value FROM file, json_each(file.info, '$.Keywords') j ORDER BY 1 COLLATE NOCASE LIMIT 500", r => r.GetString(0));

    // ---- upgraded videos waiting for a decision ----

    public sealed record Review(long Id, string Original, string Upgraded);
    public void AddReview(string original, string upgraded) => Exec("INSERT INTO review(original,upgraded,added) VALUES($a,$b,$c)", ("$a", original), ("$b", upgraded), ("$c", DateTime.Now.Ticks));
    public void EndReview(long id) => Exec("DELETE FROM review WHERE id=$i", ("$i", id));
    /// <summary>Pairs where one of the two is gone need no decision any more.</summary>
    public List<Review> Reviews()
    {
        var all = Query("SELECT id, original, upgraded FROM review ORDER BY id", r => new Review(r.GetInt64(0), r.GetString(1), r.GetString(2)));
        foreach (var r in all.Where(r => !File.Exists(r.Original) || !File.Exists(r.Upgraded))) EndReview(r.Id);
        return all.Where(r => File.Exists(r.Original) && File.Exists(r.Upgraded)).ToList();
    }

    /// <summary>Refuses a file that is damaged, not a catalog, or from a newer version of the app.</summary>
    internal static void CheckImported(string file)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        db.Open();
        using var c = db.CreateCommand();
        object? One(string sql) { c.CommandText = sql; return c.ExecuteScalar(); }
        if (One("PRAGMA integrity_check") as string != "ok" || Convert.ToInt32(One("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('file','mark','ignored','op','step')")) != 5) throw new InvalidDataException();
        var version = Convert.ToInt32(One("PRAGMA user_version"));
        if (version > SchemaVersion) throw new InvalidOperationException("These settings were exported by a newer version of the app. Use that version to import them.");
        if (version < 1) throw new InvalidDataException();
        // An operation that was cut short on another occasion is not something to carry on with here.
        c.CommandText = "UPDATE op SET status='stopped' WHERE status IN ('running','cancelled')";
        c.ExecuteNonQuery();
    }

    /// <summary>Copies the parts that cannot be rebuilt by rescanning.</summary>
    public void Backup(string toFile)
    {
        lock (_lock)
        {
            File.Delete(toFile);
            using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = toFile, Pooling = false }.ToString());
            target.Open();
            _db.BackupDatabase(target);
            using var c = target.CreateCommand();
            c.CommandText = "PRAGMA journal_mode=DELETE; DELETE FROM file; VACUUM;";
            c.ExecuteNonQuery();
        }
    }
}

/// <summary>Which folders are collections and which are protected, and what that allows.</summary>
public sealed class FolderRules(IEnumerable<string> collections, IEnumerable<string> protectedFolders)
{
    public IReadOnlyList<string> Collections { get; } = collections.Select(PathRules.Normalize).ToList();
    public IReadOnlyList<string> Protected { get; } = protectedFolders.Select(PathRules.Normalize).ToList();

    public string? CollectionOf(string path) => Collections.FirstOrDefault(c => PathRules.IsUnder(path, c));
    public bool IsProtected(string path) => Protected.Any(p => PathRules.IsUnder(path, p));
    public bool IsMarkedFolder(string path) => Collections.Concat(Protected).Any(p => PathRules.Same(p, path));
}
