using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoWeaver.Models;
using Microsoft.Data.Sqlite;

namespace AutoWeaver.Services;

/// <summary>AWFLOW container v2. Relational order/membership is authoritative; JSON holds typed action properties only.</summary>
internal static partial class WorkflowDatabase
{
    internal const int ApplicationId = 0x4157464C;
    internal static Action? BeforeCommitForTests;
    internal static Action? AfterCommitForTests;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, MaxDepth = 32 };
    internal static bool IsDatabase(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[16];
        return file.Read(header) == 16 && header.SequenceEqual("SQLite format 3\0"u8);
    }
    private static SqliteConnection Connect(string path, bool create = false, string? password = null)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path,
            Password = password ?? WorkflowKeys.Get(path), Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 5 }.ToString());
        try
        {
            connection.Open();
            Exec(connection, null, "PRAGMA temp_store=MEMORY; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL; PRAGMA trusted_schema=OFF;");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
    private static void Exec(SqliteConnection db, SqliteTransaction? tx, string sql, params object?[] values)
    {
        using var command = Command(db, tx, sql, values); command.ExecuteNonQuery();
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params object?[] values)
    {
        var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$p" + i, values[i] ?? DBNull.Value);
        return command;
    }
    private static string Scalar(SqliteConnection db, SqliteTransaction? tx, string sql)
    { using var c = Command(db, tx, sql); return Convert.ToString(c.ExecuteScalar()) ?? ""; }
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static JsonObject Node(object value) => JsonSerializer.SerializeToNode(value, value.GetType(), Json)!.AsObject();
    private static string Payload(JsonObject node, params string[] remove)
    { foreach (var key in remove) node.Remove(key); return node.ToJsonString(Json); }
    private static void CheckHeader(SqliteConnection db, SqliteTransaction? tx)
    {
        if (Scalar(db, tx, "PRAGMA application_id") != ApplicationId.ToString() || Scalar(db, tx, "PRAGMA user_version") is not ("1" or "2" or "3"))
            throw new InvalidDataException("This is not a supported AutoWeaver database. Use the app version that created it.");
        if (Scalar(db, tx, "PRAGMA quick_check") != "ok") throw new InvalidDataException("Workflow database integrity check failed. Open its recovery copy.");
        using var fk = Command(db, tx, "PRAGMA foreign_key_check"); using var reader = fk.ExecuteReader();
        if (reader.Read()) throw new InvalidDataException("Workflow memberships are damaged. Open its recovery copy.");
    }
    private static (JsonObject Document, string Revision, string? Source) Document(SqliteConnection db, SqliteTransaction tx)
    {
        CheckHeader(db, tx);
        using var meta = Command(db, tx, "SELECT revision, properties, digest, source_file FROM workflow WHERE singleton=1");
        string revision, properties, digest; string? source;
        using (var r = meta.ExecuteReader())
        { if (!r.Read()) throw new InvalidDataException("Workflow metadata is missing."); revision = r.GetString(0); properties = r.GetString(1); digest = r.GetString(2); source = r.IsDBNull(3) ? null : r.GetString(3); }
        var doc = JsonNode.Parse(properties)!.AsObject();
        var audit = new StringBuilder(properties).Append(JsonSerializer.Serialize(source));
        foreach (var table in new[] { "groups", "nests", "steps" })
        {
            var rows = new JsonArray(); var position = 0;
            var columns = table == "steps" ? "id,position,group_id,nest_id,properties" : "id,position,NULL,NULL,properties";
            using var cmd = Command(db, tx, $"SELECT {columns} FROM {table} ORDER BY position"); using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.GetInt32(1) != position++) throw new InvalidDataException("Workflow positions are not contiguous. No steps were rearranged.");
                var id = r.GetString(0); var group = r.IsDBNull(2) ? null : r.GetString(2); var nest = r.IsDBNull(3) ? null : r.GetString(3); var data = r.GetString(4);
                audit.Append(JsonSerializer.Serialize(new object?[] { table, id, position - 1, group, nest, data }));
                var node = JsonNode.Parse(data)!.AsObject();
                if (node.ContainsKey("Id") || node.ContainsKey("GroupId") || node.ContainsKey("NestId")) throw new InvalidDataException("Duplicate workflow identity in action data.");
                node["Id"] = id;
                if (table == "steps") { node["GroupId"] = group ?? ""; node["NestId"] = nest ?? ""; }
                rows.Add(node);
            }
            doc[table == "groups" ? "Groups" : table == "nests" ? "Nests" : "Steps"] = rows;
        }
        if (Hash(audit.ToString()) != digest) throw new InvalidDataException("Workflow contents do not match their saved digest. Open the recovery copy; no actions were executed.");
        return (doc, revision, source);
    }
    internal static Workflow Read(string path)
    {
        try
        {
            using var db = Connect(path); using var tx = db.BeginTransaction(deferred: true);
            var (doc, revision, source) = Document(db, tx);
            var workflow = doc.Deserialize<Workflow>(Json) ?? throw new InvalidDataException("Missing workflow.");
            WorkflowStore.Validate(workflow);
            workflow.LibrarySource = source;
            if (WorkflowKeys.IsEncrypted(path)) workflow.EncryptionIdentity = WorkflowKeys.Identity(path);
            workflow.StorageRevisions[Path.GetFullPath(path)] = revision;
            tx.Commit(); return workflow;
        }
        catch (SqliteException ex) { throw new InvalidDataException("Cannot read workflow database. Try workflow recovery or restore an external backup. " + ex.Message, ex); }
    }
    internal static Workflow Recover(string path)
    {
        var backup = path + ".previous.awflow";
        if (File.Exists(backup))
        {
            try { var copy = Read(backup); copy.FilePath = null; copy.StorageRevisions.Clear(); return copy; }
            catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException) { }
        }
        // An intact SQLite file can retain a valid earlier revision even when its current rows were changed.
        try
        {
            using var db = Connect(path);
            if (Scalar(db, null, "PRAGMA application_id") != ApplicationId.ToString() || Scalar(db, null, "PRAGMA user_version") is not ("1" or "2" or "3"))
                throw new InvalidDataException("Unsupported recovery source.");
            using var cmd = Command(db, null, "SELECT document,digest FROM revisions ORDER BY saved_at DESC");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var text = reader.GetString(0);
                if (Hash(text) != reader.GetString(1)) continue;
                var workflow = JsonSerializer.Deserialize<Workflow>(text, Json);
                if (workflow == null) continue;
                try { WorkflowStore.Validate(workflow); if(WorkflowKeys.IsEncrypted(path))workflow.EncryptionIdentity=WorkflowKeys.Identity(path); return workflow; }
                catch (InvalidDataException) { }
            }
        }
        catch (SqliteException ex) { throw new InvalidDataException("No readable recovery revision was found. Keep the damaged file and restore an external backup.", ex); }
        throw new InvalidDataException("No valid recovery revision is available. The original file has not been changed.");
    }
    internal static void Write(string path, Workflow workflow, string? sourceFile = null)
        => WriteDocument(path, workflow, sourceFile, copiedRevision: null);

    private static void WriteDocument(string path, Workflow workflow, string? sourceFile, string? copiedRevision)
    {
        WorkflowStore.Validate(workflow);
        path = Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Serialize writers; SQLite journals protect commits and revisions stay inside the workflow file.
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var existed = File.Exists(path);
        if (!existed && copiedRevision != null) throw new IOException("The workflow copy disappeared before saving.");
        var inPlace = existed;
        var encryptionKey = existed ? WorkflowKeys.Get(path) : null;
        if (existed)
        {
            var prior = Read(path); // Never overwrite a damaged workflow.
            if (workflow.StorageRevisions.TryGetValue(path, out var expected) && prior.StorageRevisions[path] != expected)
                throw new IOException("This workflow was saved by another window or process. Reopen it, or use Save Workflow As to keep your edits separately.");
            // Export / Save As can explicitly replace an unrelated document. Never
            // merge its history or recipes with the incoming workflow, or let a
            // plaintext destination strip the source's encryption.
            if (copiedRevision != null)
            {
                // A new workflow ID is intentional on import. Only a validated
                // private backup of the source may carry its original history.
                if (prior.StorageRevisions[path] != copiedRevision ||
                    (workflow.EncryptionIdentity != null && encryptionKey == null))
                    throw new IOException("The workflow copy changed before saving.");
            }
            else
            {
                inPlace = prior.Id == workflow.Id &&
                    (workflow.EncryptionIdentity == null || workflow.EncryptionIdentity == prior.EncryptionIdentity);
            }
        }
        if (!inPlace && workflow.EncryptionIdentity != null)
            encryptionKey = WorkflowKeys.GetById(workflow.EncryptionIdentity) ?? throw new WorkflowLockedException(path);
        var target = inPlace ? path : path + ".creating-" + Guid.NewGuid().ToString("N");
        try
        {
            using var db = Connect(target, create: true, password: encryptionKey);
            Exec(db, null, "PRAGMA journal_mode=DELETE;");
            using var tx = db.BeginTransaction();
            if (!inPlace)
            {
                Exec(db, tx, $"PRAGMA application_id={ApplicationId}; PRAGMA user_version=2;" + """
                    CREATE TABLE workflow(singleton INTEGER PRIMARY KEY CHECK(singleton=1), revision TEXT NOT NULL, properties TEXT NOT NULL, digest TEXT NOT NULL, source_file TEXT) STRICT;
                    CREATE TABLE groups(id TEXT PRIMARY KEY NOT NULL, position INTEGER NOT NULL UNIQUE CHECK(position>=0), properties TEXT NOT NULL) STRICT;
                    CREATE TABLE nests(id TEXT PRIMARY KEY NOT NULL, position INTEGER NOT NULL UNIQUE CHECK(position>=0), properties TEXT NOT NULL) STRICT;
                    CREATE TABLE steps(id TEXT PRIMARY KEY NOT NULL, position INTEGER NOT NULL UNIQUE CHECK(position>=0), group_id TEXT REFERENCES groups(id), nest_id TEXT REFERENCES nests(id), properties TEXT NOT NULL) STRICT;
                    CREATE TABLE revisions(revision TEXT PRIMARY KEY NOT NULL, saved_at TEXT NOT NULL, document TEXT NOT NULL, digest TEXT NOT NULL) STRICT;
                    """);
            }
            else
            {
                var old = Document(db, tx);
                if (workflow.StorageRevisions.TryGetValue(path, out var expected) && old.Revision != expected) throw new IOException("Workflow changed during save. Reopen it before saving.");
                var snapshot = old.Document.ToJsonString(Json);
                if (WorkflowHistory.Content(old.Document.Deserialize<Workflow>(Json)!) != WorkflowHistory.Content(workflow))
                    Exec(db, tx, "INSERT OR IGNORE INTO revisions VALUES($p0,$p1,$p2,$p3)", old.Revision, old.Document["UpdatedAt"]?.GetValue<string>() ?? DateTimeOffset.UtcNow.ToString("O"), snapshot, Hash(snapshot));
            }
            Exec(db, tx, HasRecipes(db, tx) ? "PRAGMA user_version=3;" : "PRAGMA user_version=2;");
            var revision = WriteCurrentDocument(db, tx, workflow, sourceFile);
            SyncOriginalRecipe(db, tx, workflow);
            // Retain all meaningful saved versions.
            Document(db, tx); // Validate exactly the rows about to be committed.
            if (TestIsolation.Active) BeforeCommitForTests?.Invoke();
            tx.Commit(); if(TestIsolation.Active) AfterCommitForTests?.Invoke(); tx.Dispose(); db.Close();
            if (!inPlace) File.Move(target, path, overwrite: existed); // Publish only a complete, verified database.
            workflow.StorageRevisions[path] = revision;
            if (encryptionKey != null) { WorkflowKeys.Remember(path,encryptionKey,false); workflow.EncryptionIdentity=WorkflowKeys.Identity(path); }
        }
        catch (SqliteException ex) { throw new IOException("The workflow could not be committed; the previous save is retained. " + ex.Message, ex); }
        finally { if (!inPlace) { if (File.Exists(target)) File.Delete(target); if (File.Exists(target + "-journal")) File.Delete(target + "-journal"); } }
    }

    private static string WriteCurrentDocument(SqliteConnection db, SqliteTransaction tx, Workflow workflow, string? sourceFile)
    {
            Exec(db, tx, "DELETE FROM steps; DELETE FROM nests; DELETE FROM groups; DELETE FROM workflow;");
            var properties = Payload(Node(workflow), "Steps", "Groups", "Nests", "Layout");
            var audit = new StringBuilder(properties).Append(JsonSerializer.Serialize(sourceFile));
            foreach (var table in new[] { "groups", "nests", "steps" })
            {
                IEnumerable<object> items = table == "groups" ? workflow.Groups : table == "nests" ? workflow.Nests : workflow.Steps;
                var position = 0;
                foreach (var item in items)
                {
                    var node = Node(item); var id = node["Id"]!.GetValue<string>();
                    var group = item is WorkflowStep s && s.GroupId.Length > 0 ? s.GroupId : null;
                    var nest = item is WorkflowStep n && n.NestId.Length > 0 ? n.NestId : null;
                    var data = Payload(node, "Id", "GroupId", "NestId");
                    audit.Append(JsonSerializer.Serialize(new object?[] { table, id, position, group, nest, data }));
                    if (table == "steps") Exec(db, tx, "INSERT INTO steps VALUES($p0,$p1,$p2,$p3,$p4)", id, position++, group, nest, data);
                    else Exec(db, tx, $"INSERT INTO {table} VALUES($p0,$p1,$p2)", id, position++, data);
                }
            }
            var revision = Guid.NewGuid().ToString("N");
            Exec(db, tx, "INSERT INTO workflow VALUES(1,$p0,$p1,$p2,$p3)", revision, properties, Hash(audit.ToString()), sourceFile);
            return revision;
    }
}
