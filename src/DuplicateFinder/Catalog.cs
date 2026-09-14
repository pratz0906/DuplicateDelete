using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DuplicateFinder;

public sealed class Catalog
{
    private readonly string connectionString;
    internal object WriteGate { get; } = new();
    private readonly object statsGate = new();
    private (string Revision, Stats Value)? cachedStats;
    private (string Revision, string[] Value)? cachedExtensions;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Columns = "f.id,f.name,f.path,f.extension,f.size,f.modified_utc,f.created_utc,f.exact_group";

    public Catalog(AppOptions options)
    {
        Directory.CreateDirectory(options.DataDirectory);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = System.IO.Path.Combine(options.DataDirectory, "catalog.db"),
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            INSERT OR IGNORE INTO settings VALUES ('active_scan',''),('revision','0'),('requires_rescan','0');
            CREATE TABLE IF NOT EXISTS files(
                id INTEGER PRIMARY KEY AUTOINCREMENT, scan_id TEXT NOT NULL,
                path TEXT NOT NULL COLLATE NOCASE, name TEXT NOT NULL COLLATE NOCASE,
                extension TEXT NOT NULL, size INTEGER NOT NULL, modified_utc TEXT NOT NULL,
                created_utc TEXT NOT NULL, normalized_name TEXT NOT NULL, bucket INTEGER NOT NULL, hash TEXT,
                identity TEXT, exact_group TEXT, UNIQUE(scan_id,path));
            CREATE INDEX IF NOT EXISTS ix_files_name ON files(scan_id,name,id);
            CREATE INDEX IF NOT EXISTS ix_files_scan_id ON files(scan_id,id);
            CREATE INDEX IF NOT EXISTS ix_files_size ON files(scan_id,size,id);
            CREATE INDEX IF NOT EXISTS ix_files_modified ON files(scan_id,modified_utc,id);
            CREATE INDEX IF NOT EXISTS ix_files_path ON files(scan_id,path,id);
            CREATE INDEX IF NOT EXISTS ix_files_extension ON files(scan_id,extension,id);
            CREATE INDEX IF NOT EXISTS ix_files_hash ON files(scan_id,hash,identity,id);
            CREATE INDEX IF NOT EXISTS ix_files_group ON files(scan_id,exact_group,id);
            CREATE INDEX IF NOT EXISTS ix_files_normalized ON files(scan_id,extension,normalized_name,bucket,id);
            CREATE TABLE IF NOT EXISTS name_tokens(
                scan_id TEXT NOT NULL, extension TEXT NOT NULL, token TEXT NOT NULL,
                bucket INTEGER NOT NULL, file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                PRIMARY KEY(scan_id,extension,token,bucket,file_id)) WITHOUT ROWID;
            CREATE VIRTUAL TABLE IF NOT EXISTS file_search USING fts5(name,path,tokenize='trigram');
            CREATE TRIGGER IF NOT EXISTS files_delete AFTER DELETE ON files BEGIN
                DELETE FROM file_search WHERE rowid=old.id;
            END;
            CREATE TABLE IF NOT EXISTS similar(
                left_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                right_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                score REAL NOT NULL,reason TEXT NOT NULL,
                PRIMARY KEY(left_id,right_id));
            CREATE INDEX IF NOT EXISTS ix_similar_right ON similar(right_id);
            CREATE TABLE IF NOT EXISTS jobs(id TEXT PRIMARY KEY,created_utc TEXT NOT NULL,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS job_items(
                id INTEGER PRIMARY KEY AUTOINCREMENT,job_id TEXT NOT NULL,path TEXT NOT NULL,
                state TEXT NOT NULL,error TEXT);
            CREATE INDEX IF NOT EXISTS ix_job_items ON job_items(job_id,id);
            CREATE TABLE IF NOT EXISTS plans(
                id TEXT PRIMARY KEY,mode TEXT NOT NULL,scan_id TEXT NOT NULL,state TEXT NOT NULL,
                created_utc TEXT NOT NULL,json TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    public SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    public static SqliteCommand Command(SqliteConnection db, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public string ActiveScan
    {
        get
        {
            using var db = Open();
            return Setting(db, "active_scan");
        }
    }

    public bool RequiresRescan
    {
        get
        {
            using var db = Open();
            return Setting(db, "requires_rescan") == "1";
        }
    }

    public void SetRequiresRescan(bool required)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var command = Command(db, "UPDATE settings SET value=$value WHERE key='requires_rescan'",
                ("$value", required ? "1" : "0"));
            command.ExecuteNonQuery();
        }
    }

    private static string Setting(SqliteConnection db, string key, SqliteTransaction? transaction = null)
    {
        using var command = Command(db, "SELECT value FROM settings WHERE key=$key", ("$key", key));
        command.Transaction = transaction;
        return (string)command.ExecuteScalar()!;
    }

    private static void BumpRevision(SqliteConnection db, SqliteTransaction? transaction = null)
    {
        using var command = Command(db, "UPDATE settings SET value=CAST(value AS INTEGER)+1 WHERE key='revision'");
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    public void InsertFiles(IReadOnlyList<FileEntry> files)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var insert = Command(db, """
                INSERT INTO files(scan_id,path,name,extension,size,modified_utc,created_utc,normalized_name,bucket)
                VALUES($scan,$path,$name,$ext,$size,$modified,$created,$normalized,$bucket) RETURNING id
                """, ("$scan", ""), ("$path", ""), ("$name", ""), ("$ext", ""), ("$size", 0L),
                ("$modified", ""), ("$created", ""), ("$normalized", ""), ("$bucket", 0));
            using var search = Command(db, "INSERT INTO file_search(rowid,name,path) VALUES($id,$name,$path)",
                ("$id", 0L), ("$name", ""), ("$path", ""));
            using var token = Command(db, """
                INSERT OR IGNORE INTO name_tokens VALUES($scan,$ext,$token,$bucket,$id)
                """, ("$scan", ""), ("$ext", ""), ("$token", ""), ("$bucket", 0), ("$id", 0L));
            insert.Transaction = search.Transaction = token.Transaction = tx;
            foreach (var file in files)
            {
                insert.Parameters["$scan"].Value = file.ScanId;
                insert.Parameters["$path"].Value = file.Path;
                insert.Parameters["$name"].Value = file.Name;
                insert.Parameters["$ext"].Value = file.Extension;
                insert.Parameters["$size"].Value = file.Size;
                insert.Parameters["$modified"].Value = file.ModifiedUtc;
                insert.Parameters["$created"].Value = file.CreatedUtc;
                insert.Parameters["$normalized"].Value = file.NormalizedName;
                insert.Parameters["$bucket"].Value = Similarity.SizeBucket(file.Size);
                var id = (long)insert.ExecuteScalar()!;
                search.Parameters["$id"].Value = id;
                search.Parameters["$name"].Value = file.Name;
                search.Parameters["$path"].Value = file.Path;
                search.ExecuteNonQuery();
                foreach (var word in Similarity.Tokens(file.NormalizedName))
                {
                    token.Parameters["$scan"].Value = file.ScanId;
                    token.Parameters["$ext"].Value = file.Extension;
                    token.Parameters["$token"].Value = word;
                    token.Parameters["$bucket"].Value = Similarity.SizeBucket(file.Size);
                    token.Parameters["$id"].Value = id;
                    token.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
    }

    public IReadOnlyList<FileRow> ScanPage(string scan, long after, bool hashCandidatesOnly, int limit = 256)
    {
        using var db = Open();
        var filter = hashCandidatesOnly
            ? "AND EXISTS(SELECT 1 FROM files other WHERE other.scan_id=f.scan_id AND other.size=f.size AND other.id<>f.id)"
            : "";
        using var command = Command(db,
            $"SELECT {Columns} FROM files f WHERE f.scan_id=$scan AND f.id>$after {filter} ORDER BY f.id LIMIT $limit",
            ("$scan", scan), ("$after", after), ("$limit", limit));
        return ReadRows(command);
    }

    public void SaveHashes(IEnumerable<(long Id, string Hash, string Identity)> hashes)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var command = Command(db, "UPDATE files SET hash=$hash,identity=$identity WHERE id=$id",
                ("$hash", ""), ("$identity", ""), ("$id", 0L));
            command.Transaction = tx;
            foreach (var item in hashes)
            {
                command.Parameters["$hash"].Value = item.Hash;
                command.Parameters["$identity"].Value = item.Identity;
                command.Parameters["$id"].Value = item.Id;
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void AssignExactGroups(string scan)
    {
        lock (WriteGate)
        {
            using var db = Open();
            // A hard-link set occupies one allocation: only one representative participates.
            using var command = Command(db, """
                UPDATE files SET exact_group=hash WHERE scan_id=$scan AND hash IS NOT NULL
                AND id IN (SELECT MIN(id) FROM files WHERE scan_id=$scan AND hash IS NOT NULL GROUP BY hash,identity)
                AND hash IN (SELECT hash FROM files WHERE scan_id=$scan AND hash IS NOT NULL
                    GROUP BY hash HAVING COUNT(DISTINCT identity)>1)
                """, ("$scan", scan));
            command.ExecuteNonQuery();
        }
    }

    public (IReadOnlyList<FileRow> Files, bool Truncated) FuzzyCandidates(string scan, FileRow file, int limit)
    {
        using var db = Open();
        var normalized = Similarity.Normalize(file.Name);
        var rows = new Dictionary<long, FileRow>();
        var visited = 0;
        var minimum = (long)Math.Ceiling(file.Size * 0.9);
        var maximum = file.Size > long.MaxValue * 0.9 ? long.MaxValue : (long)Math.Floor(file.Size / 0.9);
        var queries = new List<(string Sql, string Value)>
        {
            ($"SELECT {Columns} FROM files f WHERE f.scan_id=$scan AND f.extension=$ext AND f.normalized_name=$value AND f.bucket=$bucket AND f.id>$id ORDER BY f.id LIMIT $limit", normalized)
        };
        queries.AddRange(Similarity.Tokens(normalized).Select(token =>
            ($"SELECT {Columns} FROM name_tokens t JOIN files f ON f.id=t.file_id WHERE t.scan_id=$scan AND t.extension=$ext AND t.token=$value AND t.bucket=$bucket AND t.file_id>$id ORDER BY t.file_id LIMIT $limit", token)));
        var bucket = Similarity.SizeBucket(file.Size);
        var buckets = new[] { bucket, bucket - 1, bucket + 1, bucket - 2, bucket + 2 }.Where(b => b >= 0);
        foreach (var (sql, value) in queries)
        {
            foreach (var candidateBucket in buckets)
            {
                using var command = Command(db, sql, ("$scan", scan), ("$ext", file.Extension),
                    ("$value", value), ("$bucket", candidateBucket), ("$id", file.Id), ("$limit", limit - visited + 1));
                var candidates = ReadRows(command);
                foreach (var row in candidates)
                {
                    if (visited++ >= limit) return (rows.Values.ToArray(), true);
                    if (row.Size >= minimum && row.Size <= maximum) rows.TryAdd(row.Id, row);
                }
            }
        }
        return (rows.Values.ToArray(), false);
    }

    public void SaveSimilar(IReadOnlyList<(long Left, long Right, double Score, string Reason)> pairs)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var command = Command(db, "INSERT OR IGNORE INTO similar VALUES($left,$right,$score,$reason)",
                ("$left", 0L), ("$right", 0L), ("$score", 0.0), ("$reason", ""));
            command.Transaction = tx;
            foreach (var pair in pairs)
            {
                command.Parameters["$left"].Value = pair.Left;
                command.Parameters["$right"].Value = pair.Right;
                command.Parameters["$score"].Value = pair.Score;
                command.Parameters["$reason"].Value = pair.Reason;
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void PublishScan(string scan)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var command = Command(db, "UPDATE settings SET value=$scan WHERE key='active_scan'", ("$scan", scan));
            command.Transaction = tx;
            command.ExecuteNonQuery();
            BumpRevision(db, tx);
            tx.Commit();
        }
    }

    public void PruneInactiveScans(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            lock (WriteGate)
            {
                using var db = Open();
                using var command = Command(db, """
                    DELETE FROM files WHERE id IN (SELECT id FROM files
                        WHERE scan_id<>(SELECT value FROM settings WHERE key='active_scan') LIMIT 500)
                    """);
                if (command.ExecuteNonQuery() == 0) return;
            }
        }
    }

    public FileRow GetFile(long id)
    {
        using var db = Open();
        using var command = Command(db,
            $"SELECT {Columns} FROM files f WHERE f.id=$id AND f.scan_id=(SELECT value FROM settings WHERE key='active_scan')",
            ("$id", id));
        return ReadRows(command).SingleOrDefault() ?? throw new AppException("File no longer belongs to the active catalog.", 409);
    }

    public IReadOnlyList<FileRow> Group(long fileId)
    {
        var file = GetFile(fileId);
        if (file.ExactGroup is null) return [file];
        using var db = Open();
        using var command = Command(db,
            $"SELECT {Columns} FROM files f WHERE f.scan_id=$scan AND f.exact_group=$group ORDER BY f.created_utc,f.id LIMIT 5001",
            ("$scan", ActiveScan), ("$group", file.ExactGroup));
        var rows = ReadRows(command);
        if (rows.Count > 5000) throw new AppException("This group exceeds the 5,000-file review limit. Narrow the scan scope.", 413);
        return rows;
    }

    public IReadOnlyList<SimilarMatch> Similar(long fileId)
    {
        _ = GetFile(fileId);
        using var db = Open();
        using var command = Command(db, $"""
            SELECT {Columns},s.score,s.reason FROM similar s JOIN files f
            ON f.id=CASE WHEN s.left_id=$id THEN s.right_id ELSE s.left_id END
            WHERE s.left_id=$id OR s.right_id=$id ORDER BY s.score DESC,f.id LIMIT 100
            """, ("$id", fileId));
        using var reader = command.ExecuteReader();
        var rows = new List<SimilarMatch>();
        while (reader.Read()) rows.Add(new(ReadRow(reader), reader.GetDouble(8), reader.GetString(9)));
        return rows;
    }

    private sealed record Cursor(string Signature, long Id, string Value);

    public static void ValidateQuery(FileQuery query)
    {
        if (query.Limit is < 1 or > 500 || query.MinSize < 0 || query.MaxSize < 0 ||
            (query.MaxSize.HasValue && query.MaxSize < query.MinSize))
            throw new AppException("Invalid page or size range.");
        if (query.Kind is not ("all" or "exact" or "fuzzy") ||
            query.Sort is not ("name" or "size" or "modified" or "path") ||
            query.Direction is not ("asc" or "desc"))
            throw new AppException("Invalid filter or sort.");
        if (query.Search.Length is > 0 and < 3 || query.Search.Length > 200)
            throw new AppException("Search must contain between 3 and 200 characters.");
    }

    private static string SortColumn(string sort) => sort switch
    {
        "size" => "f.size", "modified" => "f.modified_utc", "path" => "f.path", _ => "f.name"
    };

    private static (StringBuilder Where, List<(string, object?)> Parameters) Filter(FileQuery query, string scan)
    {
        var where = new StringBuilder("f.scan_id=$scan");
        var parameters = new List<(string, object?)> { ("$scan", scan) };
        if (query.Kind == "exact") where.Append(" AND f.exact_group IS NOT NULL");
        if (query.Kind == "fuzzy") where.Append(" AND (EXISTS(SELECT 1 FROM similar s WHERE s.left_id=f.id) OR EXISTS(SELECT 1 FROM similar s WHERE s.right_id=f.id))");
        if (query.Search.Length > 0)
        {
            where.Append(" AND f.id IN (SELECT rowid FROM file_search WHERE file_search MATCH $search)");
            parameters.Add(("$search", "\"" + query.Search.Replace("\"", "\"\"") + "\""));
        }
        if (query.Extension.Length > 0)
        {
            where.Append(" AND f.extension=$ext");
            parameters.Add(("$ext", query.Extension.ToLowerInvariant()));
        }
        if (query.MinSize > 0) { where.Append(" AND f.size >= $min"); parameters.Add(("$min", query.MinSize)); }
        if (query.MaxSize is { } maximum) { where.Append(" AND f.size <= $max"); parameters.Add(("$max", maximum)); }
        return (where, parameters);
    }

    public FilePage Query(FileQuery query)
    {
        ValidateQuery(query);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var scan = Setting(db, "active_scan", tx);
        var revision = Setting(db, "revision", tx);
        var signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(query with { After = null }, Json) + "|" + revision)));
        Cursor? cursor = null;
        if (query.After is not null)
        {
            try { cursor = JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(query.After), Json); }
            catch (Exception ex) when (ex is FormatException or JsonException)
            { throw new AppException("Invalid page cursor."); }
            if (cursor is null || cursor.Signature != signature)
                throw new AppException("Results changed. Return to the first page.", 409);
        }
        var column = SortColumn(query.Sort);
        var direction = query.Direction == "desc" ? "DESC" : "ASC";
        var op = direction == "DESC" ? "<" : ">";
        var (where, parameters) = Filter(query, scan);
        parameters.Add(("$limit", query.Limit + 1));
        if (cursor is not null)
        {
            where.Append($" AND ({column},f.id) {op} ($value,$id)");
            if (query.Sort == "size" && !long.TryParse(cursor.Value, out _))
                throw new AppException("Invalid size cursor.");
            parameters.Add(("$value", query.Sort == "size" ? long.Parse(cursor.Value) : cursor.Value));
            parameters.Add(("$id", cursor.Id));
        }
        using var command = Command(db, $"SELECT {Columns} FROM files f WHERE {where} ORDER BY {column} {direction},f.id {direction} LIMIT $limit", parameters.ToArray());
        command.Transaction = tx;
        var rows = ReadRows(command);
        string? next = null;
        if (rows.Count > query.Limit)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            var value = query.Sort switch
            {
                "size" => last.Size.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "modified" => last.ModifiedUtc, "path" => last.Path, _ => last.Name
            };
            next = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new Cursor(signature, last.Id, value), Json));
        }
        return new(rows, next, Extensions(db, revision, scan, tx));
    }

    private string[] Extensions(SqliteConnection db, string revision, string scan, SqliteTransaction transaction)
    {
        lock (statsGate)
        {
            if (cachedExtensions is { } cached && cached.Revision == revision) return cached.Value;
            using var command = Command(db, "SELECT DISTINCT extension FROM files WHERE scan_id=$scan AND extension<>'' ORDER BY extension", ("$scan", scan));
            command.Transaction = transaction;
            using var reader = command.ExecuteReader();
            var extensions = new List<string>();
            while (reader.Read()) extensions.Add(reader.GetString(0));
            var result = extensions.ToArray();
            cachedExtensions = (revision, result);
            return result;
        }
    }

    public Stats GetStats()
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var revision = Setting(db, "revision", tx);
        lock (statsGate)
        {
            if (cachedStats is { } cached && cached.Revision == revision) return cached.Value;
            var scan = Setting(db, "active_scan", tx);
            using var command = Command(db, """
                SELECT (SELECT COUNT(*) FROM files WHERE scan_id=$scan),
                (SELECT COUNT(DISTINCT exact_group) FROM files WHERE scan_id=$scan),
                (SELECT COUNT(*) FROM similar s JOIN files f ON f.id=s.left_id WHERE f.scan_id=$scan),
                (SELECT COALESCE(SUM(bytes),0) FROM (SELECT SUM(size)-MIN(size) bytes FROM files
                    WHERE scan_id=$scan AND exact_group IS NOT NULL GROUP BY exact_group))
                """, ("$scan", scan));
            command.Transaction = tx;
            using var reader = command.ExecuteReader();
            reader.Read();
            var result = new Stats(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
            cachedStats = (revision, result);
            return result;
        }
    }

    public static List<FileRow> ReadRows(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var result = new List<FileRow>();
        while (reader.Read()) result.Add(ReadRow(reader));
        return result;
    }

    private static FileRow ReadRow(SqliteDataReader reader) => new(reader.GetInt64(0), reader.GetString(1),
        reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5),
        reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7));

    public void SaveJob(Job job)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var command = Command(db, """
                INSERT INTO jobs VALUES($id,$created,$json) ON CONFLICT(id) DO UPDATE SET json=$json
                """, ("$id", job.Id), ("$created", job.CreatedUtc), ("$json", JsonSerializer.Serialize(job, Json)));
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<Job> Jobs()
    {
        using var db = Open();
        using var command = Command(db, "SELECT json FROM jobs ORDER BY created_utc DESC LIMIT 20");
        using var reader = command.ExecuteReader();
        var jobs = new List<Job>();
        while (reader.Read()) jobs.Add(JsonSerializer.Deserialize<Job>(reader.GetString(0), Json)!);
        return jobs;
    }

    public void RecoverInterruptedJobs()
    {
        foreach (var job in Jobs().Where(j => j.State is "running" or "queued"))
            SaveJob(job with { State = "interrupted", Message = "Application stopped before completion. No destructive work was retried. Rescan before further cleanup.", UpdatedUtc = DateTime.UtcNow.ToString("O") });
        lock (WriteGate)
        {
            using var db = Open();
            using var command = Command(db, "UPDATE plans SET state='expired' WHERE state IN ('planned','executing'); UPDATE job_items SET state='interrupted',error='Outcome uncertain after restart; rescan required.' WHERE state='running'");
            command.ExecuteNonQuery();
        }
    }

    public long AddItem(string job, string path, string state, string? error = null)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var command = Command(db, "INSERT INTO job_items(job_id,path,state,error) VALUES($job,$path,$state,$error) RETURNING id",
                ("$job", job), ("$path", path), ("$state", state), ("$error", error));
            return (long)command.ExecuteScalar()!;
        }
    }

    public void CompleteItem(long item, string state, string? error = null, long? removedFile = null,
        (long Id, string Path, string Name)? renamed = null)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var update = Command(db, "UPDATE job_items SET state=$state,error=$error WHERE id=$id",
                ("$state", state), ("$error", error), ("$id", item));
            update.Transaction = tx;
            update.ExecuteNonQuery();
            if (removedFile.HasValue || renamed.HasValue)
            {
                var id = removedFile ?? renamed!.Value.Id;
                if (removedFile.HasValue)
                {
                    using var remove = Command(db, "DELETE FROM files WHERE id=$id", ("$id", id));
                    remove.Transaction = tx;
                    remove.ExecuteNonQuery();
                }

                else
                {
                    var row = renamed!.Value;
                    using var change = Command(db, """
                        UPDATE files SET path=$path,name=$name,extension=$ext,normalized_name=$normalized WHERE id=$id;
                        DELETE FROM file_search WHERE rowid=$id;
                        INSERT INTO file_search(rowid,name,path) VALUES($id,$name,$path);
                        DELETE FROM name_tokens WHERE file_id=$id;
                        DELETE FROM similar WHERE left_id=$id OR right_id=$id;
                        """, ("$id", id), ("$path", row.Path), ("$name", row.Name),
                        ("$ext", System.IO.Path.GetExtension(row.Name).ToLowerInvariant()),
                        ("$normalized", Similarity.Normalize(row.Name)));
                    change.Transaction = tx;
                    change.ExecuteNonQuery();
                }
                BumpRevision(db, tx);
            }
            tx.Commit();
        }
    }

    public void CompleteItems(IReadOnlyList<ItemOutcome> outcomes)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var update = Command(db, "UPDATE job_items SET state=$state,error=$error WHERE id=$id",
                ("$state", ""), ("$error", ""), ("$id", 0L));
            using var remove = Command(db, "DELETE FROM files WHERE id=$id", ("$id", 0L));
            update.Transaction = remove.Transaction = tx;
            var changed = false;
            foreach (var outcome in outcomes)
            {
                update.Parameters["$state"].Value = outcome.State;
                update.Parameters["$error"].Value = (object?)outcome.Error ?? DBNull.Value;
                update.Parameters["$id"].Value = outcome.ItemId;
                update.ExecuteNonQuery();
                if (outcome.RemovedFileId is { } id)
                {
                    remove.Parameters["$id"].Value = id;
                    remove.ExecuteNonQuery();
                    changed = true;
                }
            }
            if (changed) BumpRevision(db, tx);
            tx.Commit();
        }
    }

    public async Task Export(FileQuery query, TextWriter writer, CancellationToken token)
    {
        ValidateQuery(query);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var (where, parameters) = Filter(query, Setting(db, "active_scan", tx));
        var direction = query.Direction == "desc" ? "DESC" : "ASC";
        using var command = Command(db, $"SELECT {Columns} FROM files f WHERE {where} ORDER BY {SortColumn(query.Sort)} {direction},f.id {direction}", parameters.ToArray());
        command.Transaction = tx;
        using var reader = command.ExecuteReader();
        await writer.WriteLineAsync("Name,Path,Extension,Size,ModifiedUtc,CreatedUtc,ExactGroup");
        var count = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var file = ReadRow(reader);
            await writer.WriteLineAsync(string.Join(",", Csv(file.Name), Csv(file.Path), Csv(file.Extension),
                file.Size.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Csv(file.ModifiedUtc), Csv(file.CreatedUtc), Csv(file.ExactGroup ?? "")));
            if (++count % 500 == 0) await writer.FlushAsync(token);
        }
    }

    private static string Csv(string value)
    {
        if (value.Length > 0 && "=+-@\t\r\n".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public void RefreshSingletonGroups()
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var command = Command(db, """
                UPDATE files SET exact_group=NULL WHERE scan_id=$scan AND exact_group IN
                    (SELECT exact_group FROM files WHERE scan_id=$scan AND exact_group IS NOT NULL
                     GROUP BY exact_group HAVING COUNT(*)<2)
                """, ("$scan", ActiveScan));
            command.ExecuteNonQuery();
            BumpRevision(db);
        }
    }

    public object Items(string job, long after, int limit)
    {
        if (limit is < 1 or > 500 || after < 0) throw new AppException("Invalid result window.");
        using var db = Open();
        using var command = Command(db, "SELECT id,path,state,error FROM job_items WHERE job_id=$job AND id>$after ORDER BY id LIMIT $limit",
            ("$job", job), ("$after", after), ("$limit", limit + 1));
        using var reader = command.ExecuteReader();
        var items = new List<JobItem>();
        while (reader.Read()) items.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3)));
        long? next = null;
        if (items.Count > limit) { items.RemoveAt(items.Count - 1); next = items[^1].Id; }
        return new { items, nextAfter = next };
    }

    public void SavePlan(StoredPlan plan)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var command = Command(db, "INSERT INTO plans VALUES($id,$mode,$scan,$state,$created,$json)",
                ("$id", plan.Id), ("$mode", plan.Mode), ("$scan", plan.ScanId), ("$state", plan.State),
                ("$created", DateTime.UtcNow.ToString("O")), ("$json", JsonSerializer.Serialize(plan, Json)));
            command.ExecuteNonQuery();
        }
    }

    public StoredPlan LoadPlan(string id)
    {
        using var db = Open();
        using var command = Command(db, "SELECT json,state,created_utc FROM plans WHERE id=$id", ("$id", id));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new AppException("Deletion plan not found.", 404);
        var plan = JsonSerializer.Deserialize<StoredPlan>(reader.GetString(0), Json)! with { State = reader.GetString(1) };
        if (DateTime.Parse(reader.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind) < DateTime.UtcNow.AddMinutes(-30))
            throw new AppException("Deletion plan expired. Review the files again.", 409);
        return plan;
    }

    public void SetPlanState(string id, string state)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var command = Command(db, "UPDATE plans SET state=$state WHERE id=$id", ("$id", id), ("$state", state));
            command.ExecuteNonQuery();
        }
    }

    public void MarkUnfinishedItems(string job)
    {
        lock (WriteGate)
        {
            using var db = Open();
            using var command = Command(db, """
                UPDATE job_items SET state='interrupted',
                    error='No confirmed final outcome; rescan before cleanup.'
                WHERE job_id=$job AND state='running'
                """, ("$job", job));
            command.ExecuteNonQuery();
        }
    }
}
