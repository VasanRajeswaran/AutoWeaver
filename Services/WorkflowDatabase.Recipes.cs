using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoWeaver.Models;
using AutoWeaver.Services.Recipes;
using Microsoft.Data.Sqlite;

namespace AutoWeaver.Services;

internal static partial class WorkflowDatabase
{
    private static bool HasRecipes(SqliteConnection db, SqliteTransaction tx) =>
        Scalar(db, tx, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='recipe_settings'") == "1";

    /// <summary>Explicit, atomic migration. No sidecars and no changes to the original step order.</summary>
    internal static RecipeCatalog InitializeRecipes(string path)
    {
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        using var db = Connect(path); using var tx = db.BeginTransaction();
        var source = Document(db, tx);
        if (!HasRecipes(db, tx))
        {
            Exec(db, tx, """
                CREATE TABLE recipe_settings(singleton INTEGER PRIMARY KEY CHECK(singleton=1), revision TEXT NOT NULL,
                    original_recipe TEXT NOT NULL, default_recipe TEXT NOT NULL, matching INTEGER NOT NULL CHECK(matching IN (0,1)),
                    fingerprint_key BLOB NOT NULL CHECK(length(fingerprint_key)=32)) STRICT;
                CREATE TABLE recipes(id TEXT PRIMARY KEY NOT NULL, name TEXT NOT NULL, enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
                    current_revision TEXT, runs INTEGER NOT NULL DEFAULT 0, successes INTEGER NOT NULL DEFAULT 0, last_success TEXT,
                    FOREIGN KEY(current_revision) REFERENCES recipe_versions(id) DEFERRABLE INITIALLY DEFERRED) STRICT;
                CREATE TABLE recipe_versions(id TEXT PRIMARY KEY NOT NULL, recipe_id TEXT NOT NULL REFERENCES recipes(id),
                    ordinal INTEGER NOT NULL CHECK(ordinal>0), saved_at TEXT NOT NULL, step_count INTEGER NOT NULL CHECK(step_count>=0),
                    parent_id TEXT, restored_from TEXT, source_revision TEXT, payload TEXT NOT NULL, digest TEXT NOT NULL,
                    UNIQUE(recipe_id,ordinal)) STRICT;
                CREATE INDEX recipe_version_history ON recipe_versions(recipe_id,ordinal DESC);
                """);
            var flow = source.Document.Deserialize<Workflow>(Json)!;
            var original = Guid.NewGuid().ToString("N");
            Exec(db, tx, "INSERT INTO recipes(id,name,enabled) VALUES($p0,'Original recipe',1)", original);
            Exec(db, tx, "INSERT INTO recipe_settings VALUES(1,$p0,$p1,$p1,0,$p2)", Guid.NewGuid().ToString("N"), original, RandomNumberGenerator.GetBytes(32));
            // Read one legacy revision at a time; no eager history graph or recursive Workflow payload.
            using (var command = Command(db, tx, "SELECT revision,saved_at,document,digest FROM revisions ORDER BY saved_at,rowid"))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    var json = reader.GetString(2);
                    if (Hash(json) != reader.GetString(3)) throw new InvalidDataException("A historical workflow revision is damaged. Recipe migration was rolled back.");
                    var historical = JsonSerializer.Deserialize<Workflow>(json, Json)!;
                    WorkflowStore.Validate(historical);
                    CommitRecipe(db, tx, original, RecipeRecording.Capture(historical), reader.GetString(1), sourceRevision: reader.GetString(0));
                }
            CommitRecipe(db, tx, original, RecipeRecording.Capture(flow), flow.UpdatedAt.ToString("O"), sourceRevision: source.Revision);
            Exec(db, tx, "PRAGMA user_version=3;");
            if (TestIsolation.Active) BeforeCommitForTests?.Invoke();
        }
        var catalog = ReadRecipeCatalog(db, tx); tx.Commit(); if(TestIsolation.Active) AfterCommitForTests?.Invoke(); return catalog;
    }

    internal static RecipeCatalog? RecipeCatalogFor(string path)
    {
        using var db = Connect(path); using var tx = db.BeginTransaction(deferred: true);
        CheckHeader(db, tx);
        return HasRecipes(db, tx) ? ReadRecipeCatalog(db, tx) : null;
    }

    private static RecipeCatalog ReadRecipeCatalog(SqliteConnection db, SqliteTransaction tx)
    {
        string revision, original, selected; bool enabled;
        using (var command = Command(db, tx, "SELECT revision,original_recipe,default_recipe,matching FROM recipe_settings WHERE singleton=1"))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidDataException("Recipe settings are missing.");
            revision = reader.GetString(0); original = reader.GetString(1); selected = reader.GetString(2); enabled = reader.GetInt32(3) != 0;
        }
        var rows = new List<RecipeInfo>();
        using (var command = Command(db, tx, "SELECT r.id,r.name,r.enabled,r.current_revision,v.ordinal,v.step_count,v.saved_at,r.runs,r.successes,r.last_success,COALESCE(json_extract(v.payload,'$.SideRecipe'),0) FROM recipes r JOIN recipe_versions v ON v.id=r.current_revision AND v.recipe_id=r.id ORDER BY r.rowid"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2) != 0,
                reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5), DateTimeOffset.Parse(reader.GetString(6)),
                reader.GetInt64(7), reader.GetInt64(8), reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9)), reader.GetInt32(10) != 0));
        if (!rows.Any(r => r.Id == original) || !rows.Any(r => r.Id == selected && r.Enabled && !r.SideRecipe))
            throw new InvalidDataException("The original or enabled default recipe is missing.");
        return new(revision, original, selected, enabled, rows);
    }

    /// <summary>Metadata only; revision bodies are loaded on selection, not with the list.</summary>
    internal static IReadOnlyList<RecipeVersionInfo> RecipeHistory(string path, string recipe, int offset = 0, int count = 50)
    {
        if (offset < 0 || count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(count));
        using var db = Connect(path); using var tx = db.BeginTransaction(deferred: true); CheckHeader(db, tx);
        var rows = new List<RecipeVersionInfo>();
        using var command = Command(db, tx, "SELECT id,recipe_id,ordinal,saved_at,step_count,parent_id,restored_from,digest FROM recipe_versions WHERE recipe_id=$p0 ORDER BY ordinal DESC LIMIT $p1 OFFSET $p2", recipe, count, offset);
        using var reader = command.ExecuteReader();
        while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), DateTimeOffset.Parse(reader.GetString(3)),
            reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7)));
        return rows;
    }

    internal static RecipeRecording ReadRecipe(string path, string recipe, string revision)
    {
        using var db = Connect(path); using var tx = db.BeginTransaction(deferred: true); CheckHeader(db, tx);
        return ReadRecipe(db, tx, recipe, revision);
    }
    private static RecipeRecording ReadRecipe(SqliteConnection db, SqliteTransaction tx, string recipe, string revision)
    {
        using var command = Command(db, tx, "SELECT payload,digest FROM recipe_versions WHERE id=$p0 AND recipe_id=$p1", revision, recipe);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("The selected recipe revision no longer exists.");
        var payload = reader.GetString(0);
        if (Hash(payload) != reader.GetString(1)) throw new InvalidDataException("The recipe revision failed its integrity check.");
        var result = JsonSerializer.Deserialize<RecipeRecording>(payload, Json) ?? throw new InvalidDataException("The recipe recording is missing.");
        result.Validate(); return result;
    }

    private static string CommitRecipe(SqliteConnection db, SqliteTransaction tx, string recipe, RecipeRecording recording,
        string savedAt, string? restoredFrom = null, string? sourceRevision = null)
    {
        recording.Validate();
        var payload = JsonSerializer.Serialize(recording, Json); var digest = Hash(payload);
        string? parent = null; int next = 1;
        using (var command = Command(db, tx, "SELECT v.id,v.ordinal,v.digest,v.payload FROM recipes r JOIN recipe_versions v ON r.current_revision=v.id WHERE r.id=$p0", recipe))
        using (var reader = command.ExecuteReader())
            if (reader.Read())
            {
                parent = reader.GetString(0); next = reader.GetInt32(1) + 1;
                var previous = reader.GetString(3);
                if (Hash(previous) != reader.GetString(2)) throw new InvalidDataException("The current recipe revision is damaged. It was not overwritten.");
                if (restoredFrom == null && (digest == reader.GetString(2) || RecipeContent(previous) == RecipeContent(payload))) return parent;
            }
        var id = Guid.NewGuid().ToString("N");
        Exec(db, tx, "INSERT INTO recipe_versions VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9)",
            id, recipe, next, savedAt, recording.Steps.Count, parent, restoredFrom, sourceRevision, payload, digest);
        Exec(db, tx, "UPDATE recipes SET current_revision=$p0 WHERE id=$p1", id, recipe);
        return id;
    }

    private static string RecipeContent(string payload)
    {
        var node = JsonNode.Parse(payload)!.AsObject();
        foreach (var collection in new[] { "Groups", "Nests" })
            if (node[collection] is JsonArray items)
                foreach (var item in items.OfType<JsonObject>()) item.Remove("Collapsed");
        return node.ToJsonString();
    }

    private static RecipeCatalog MutateRecipes(string path, string expectedCatalog, Action<SqliteConnection, SqliteTransaction, RecipeCatalog> change)
    {
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        using var db = Connect(path); using var tx = db.BeginTransaction(); CheckHeader(db, tx);
        var catalog = ReadRecipeCatalog(db, tx);
        if (catalog.Revision != expectedCatalog) throw new IOException("Recipes changed in another window. Refresh before saving your changes.");
        change(db, tx, catalog);
        Exec(db, tx, "UPDATE recipe_settings SET revision=$p0", Guid.NewGuid().ToString("N"));
        var updated = ReadRecipeCatalog(db, tx);
        if (TestIsolation.Active) BeforeCommitForTests?.Invoke();
        tx.Commit(); if(TestIsolation.Active) AfterCommitForTests?.Invoke(); return updated;
    }
    private static void RecipeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl))
            throw new InvalidDataException("Recipe names must contain 1–200 printable characters.");
    }
    internal static RecipeCatalog AddRecipe(string path, string expectedCatalog, string name, RecipeRecording recording) =>
        MutateRecipes(path, expectedCatalog, (db, tx, _) =>
        {
            RecipeName(name); var id = Guid.NewGuid().ToString("N");
            Exec(db, tx, "INSERT INTO recipes(id,name,enabled) VALUES($p0,$p1,1)", id, name.Trim());
            CommitRecipe(db, tx, id, recording, DateTimeOffset.UtcNow.ToString("O"));
        });
    internal static RecipeCatalog SaveRecipe(string path, string expectedCatalog, string recipe, string expectedRevision, RecipeRecording recording, string? restore = null) =>
        MutateRecipes(path, expectedCatalog, (db, tx, catalog) =>
        {
            var current = catalog.Recipes.SingleOrDefault(r => r.Id == recipe) ?? throw new InvalidDataException("Recipe no longer exists.");
            if (current.CurrentRevision != expectedRevision) throw new IOException("This recipe was edited elsewhere. Refresh its version history.");
            var value = restore == null ? recording : ReadRecipe(db, tx, recipe, restore);
            CommitRecipe(db, tx, recipe, value, DateTimeOffset.UtcNow.ToString("O"), restore);
            if (recipe == catalog.OriginalRecipe) WriteOriginalRecipeProjection(db, tx, value);
        });
    internal static RecipeCatalog ConfigureRecipe(string path, string expectedCatalog, string recipe, string name, bool enabled, bool makeDefault = false) =>
        MutateRecipes(path, expectedCatalog, (db, tx, catalog) =>
        {
            RecipeName(name);
            if (!catalog.Recipes.Any(r => r.Id == recipe)) throw new InvalidDataException("Recipe no longer exists.");
            if (makeDefault && catalog.Recipes.Single(r => r.Id == recipe).SideRecipe) throw new InvalidOperationException("A side recipe cannot be the default journey.");
            if (!enabled && (catalog.DefaultRecipe == recipe || makeDefault)) throw new InvalidOperationException("The default recipe must stay enabled.");
            Exec(db, tx, "UPDATE recipes SET name=$p0,enabled=$p1 WHERE id=$p2", name.Trim(), enabled ? 1 : 0, recipe);
            if (makeDefault) Exec(db, tx, "UPDATE recipe_settings SET default_recipe=$p0", recipe);
        });
    internal static RecipeCatalog SetRecipeMatching(string path, string expectedCatalog, bool enabled) =>
        MutateRecipes(path, expectedCatalog, (db, tx, _) => Exec(db, tx, "UPDATE recipe_settings SET matching=$p0", enabled ? 1 : 0));

    private static void WriteOriginalRecipeProjection(SqliteConnection db, SqliteTransaction tx, RecipeRecording recording)
    {
        var old = Document(db, tx); var flow = old.Document.Deserialize<Workflow>(Json)!;
        var snapshot = old.Document.ToJsonString(Json);
        Exec(db, tx, "INSERT OR IGNORE INTO revisions VALUES($p0,$p1,$p2,$p3)", old.Revision, flow.UpdatedAt.ToString("O"), snapshot, Hash(snapshot));
        recording.ApplyTo(flow); WorkflowStore.Validate(flow); flow.UpdatedAt = DateTimeOffset.UtcNow;
        WriteCurrentDocument(db, tx, flow, old.Source);
        Document(db, tx);
    }

    internal static RecipeCatalog DeleteRecipe(string path, string expectedCatalog, string recipe) =>
        MutateRecipes(path, expectedCatalog, (db, tx, catalog) =>
        {
            if (recipe == catalog.DefaultRecipe) throw new InvalidOperationException("Choose another default recipe before deleting this one.");
            if (!catalog.Recipes.Any(r => r.Id == recipe)) throw new InvalidDataException("Recipe no longer exists.");
            if (recipe == catalog.OriginalRecipe)
            {
                var next = catalog.Recipes.Single(r => r.Id == catalog.DefaultRecipe);
                WriteOriginalRecipeProjection(db, tx, ReadRecipe(db, tx, next.Id, next.CurrentRevision));
                Exec(db, tx, "UPDATE recipe_settings SET original_recipe=$p0", next.Id);
            }
            Exec(db, tx, "UPDATE recipes SET current_revision=NULL WHERE id=$p0", recipe);
            Exec(db, tx, "DELETE FROM recipe_versions WHERE recipe_id=$p0", recipe);
            Exec(db, tx, "DELETE FROM recipes WHERE id=$p0", recipe);
        });

    // Called inside the normal workflow save transaction, so an ordinary edit never leaves
    // the original recipe behind its visible recording. Does not change alternative recordings.
    private static void SyncOriginalRecipe(SqliteConnection db, SqliteTransaction tx, Workflow workflow)
    {
        if (!HasRecipes(db, tx)) return;
        var catalog = ReadRecipeCatalog(db, tx);
        var old = catalog.Recipes.Single(r => r.Id == catalog.OriginalRecipe).CurrentRevision;
        var current = CommitRecipe(db, tx, catalog.OriginalRecipe, RecipeRecording.Capture(workflow), workflow.UpdatedAt.ToString("O"));
        if (current != old) Exec(db, tx, "UPDATE recipe_settings SET revision=$p0", Guid.NewGuid().ToString("N"));
    }
}
