using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoWeaver.Models;
using Microsoft.Data.Sqlite;
namespace AutoWeaver.Services;

internal sealed record WorkflowRevision(string Id, string SavedAt, Workflow Document, bool Current)
{ public string DisplaySavedAt => DateTimeOffset.TryParse(SavedAt,out var time) ? time.ToLocalTime().ToString("dd MMM yyyy · HH:mm") : SavedAt;
  public override string ToString() => (Current ? "Current · " : "") + (DateTimeOffset.TryParse(SavedAt,out var time) ? time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : SavedAt) + " · " + Document.Steps.Count + " steps"; }
internal sealed record WorkflowHistoryRow(string Id, string SavedAt, int StepCount, bool Current)
{
    public string DisplaySavedAt => DateTimeOffset.TryParse(SavedAt,out var time)
        ? time.ToLocalTime().ToString("dd MMM yyyy · HH:mm") : SavedAt;
}

internal static class WorkflowHistory
{
    internal static string Content(Workflow flow)
    {
        var node=JsonSerializer.SerializeToNode(flow)!.AsObject();
        foreach(var key in new[]{"UpdatedAt","CreatedAt","SavedWith","Editor","LastRun","Layout"}) node.Remove(key);
        foreach(var name in new[]{"Groups","Nests"}) if(node[name] is JsonArray items) foreach(var item in items.OfType<JsonObject>()) item.Remove("Collapsed");
        return node.ToJsonString();
    }
    internal static string Compare(Workflow older, Workflow newer)
    {
        if (ReferenceEquals(older,newer)) return "No workflow changes.";
        var lines=new List<string>(); var a=older.Steps.ToDictionary(s=>s.Id); var b=newer.Steps.ToDictionary(s=>s.Id);
        var oldPositions=older.Steps.Select((step,index)=>(step.Id,index)).ToDictionary(p=>p.Id,p=>p.index);
        var newPositions=newer.Steps.Select((step,index)=>(step.Id,index)).ToDictionary(p=>p.Id,p=>p.index);
        foreach(var step in older.Steps.Where(s=>!b.ContainsKey(s.Id))) lines.Add("Removed step: "+step.Label);
        foreach(var step in newer.Steps.Where(s=>!a.ContainsKey(s.Id))) lines.Add("Added step: "+step.Label);
        foreach(var step in newer.Steps.Where(s=>a.ContainsKey(s.Id)))
        {
            if(oldPositions[step.Id] != newPositions[step.Id]) lines.Add("Moved step: "+step.Label+" ("+(oldPositions[step.Id]+1)+" → "+(newPositions[step.Id]+1)+")");
            Diff(JsonSerializer.SerializeToNode(a[step.Id]),JsonSerializer.SerializeToNode(step),"Step '"+step.Label+"'",lines);
        }
        var old=JsonNode.Parse(Content(older))!.AsObject(); var now=JsonNode.Parse(Content(newer))!.AsObject(); old.Remove("Steps"); now.Remove("Steps");
        Diff(old,now,"Workflow",lines);
        return lines.Count==0 ? "No workflow changes." : string.Join("\n",lines);
    }
    private static void Diff(JsonNode? a,JsonNode? b,string path,List<string> lines)
    {
        if(JsonNode.DeepEquals(a,b))return;
        if(a is JsonObject x && b is JsonObject y) { foreach(var key in x.Select(p=>p.Key).Union(y.Select(p=>p.Key))) Diff(x[key],y[key],path+" / "+key,lines); return; }
        string Value(JsonNode? n) { var s=n?.ToJsonString()??"null"; return s.Length>300?s[..300]+"…":s; }
        lines.Add(path+": "+Value(a)+" → "+Value(b));
    }
}
internal static partial class WorkflowDatabase
{
    internal static int DeleteHistory(string path, string expectedCurrentRevision, IEnumerable<string> revisionIds)
    {
        path = Path.GetFullPath(path);
        var ids = revisionIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return 0;
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        using var db = Connect(path);
        Exec(db, null, "PRAGMA secure_delete=ON;");
        using var tx = db.BeginTransaction();
        var current = Document(db, tx);
        if (current.Revision != expectedCurrentRevision)
            throw new IOException("The workflow changed in another window. Refresh its version history before deleting versions.");
        if (ids.Contains(current.Revision, StringComparer.Ordinal))
            throw new InvalidOperationException("The current version cannot be deleted. Roll back to an older version first if you want to keep that version instead.");
        // Validate the complete selection before deleting anything: another manager may have pruned it.
        var available = new HashSet<string>(StringComparer.Ordinal);
        using (var command = Command(db, tx, "SELECT revision FROM revisions"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) available.Add(reader.GetString(0));
        if (ids.Any(id => !available.Contains(id)))
            throw new IOException("The version history changed. Refresh it and select the versions again.");
        foreach (var id in ids) Exec(db, tx, "DELETE FROM revisions WHERE revision=$p0", id);
        if (TestIsolation.Active) BeforeCommitForTests?.Invoke();
        tx.Commit();
        return ids.Length;
    }

    // The manager holds one current document and a metadata list, never a graph of
    // every saved workflow. Open each selected revision from the same file on demand.
    internal static (Workflow Current, IReadOnlyList<WorkflowHistoryRow> Rows) HistoryIndex(string path)
    {
        using var db=Connect(path);
        using var tx=db.BeginTransaction(deferred:true);
        var current=Document(db,tx);
        var flow=current.Document.Deserialize<Workflow>(Json) ?? throw new InvalidDataException("Missing workflow.");
        WorkflowStore.Validate(flow);
        var rows=new List<WorkflowHistoryRow> { new(current.Revision,flow.UpdatedAt.ToString("O"),flow.Steps.Count,true) };
        using var cmd=Command(db,tx,"SELECT revision,saved_at,COALESCE(json_array_length(document,'$.Steps'),0) FROM revisions ORDER BY saved_at DESC,rowid DESC");
        using var reader=cmd.ExecuteReader();
        while(reader.Read()) rows.Add(new(reader.GetString(0),reader.GetString(1),reader.GetInt32(2),false));
        return (flow,rows);
    }

    internal static Workflow ReadHistorySelection(string path, string expectedCurrent, string revision)
    {
        using var db=Connect(path);
        using var tx=db.BeginTransaction(deferred:true);
        var current=Document(db,tx);
        if(current.Revision!=expectedCurrent)
            throw new IOException("The workflow has changed. Refresh its history and select a version again.");
        if(revision==expectedCurrent)
        {
            var flow=current.Document.Deserialize<Workflow>(Json) ?? throw new InvalidDataException("Missing workflow.");
            WorkflowStore.Validate(flow);
            return flow;
        }
        using var cmd=Command(db,tx,"SELECT document,digest FROM revisions WHERE revision=$p0",revision);
        using var row=cmd.ExecuteReader();
        if(!row.Read()) throw new IOException("That version is no longer available. Refresh the workflow history.");
        var text=row.GetString(0);
        if(Hash(text)!=row.GetString(1)) throw new InvalidDataException("The selected historical version is damaged.");
        var historical=JsonSerializer.Deserialize<Workflow>(text,Json) ?? throw new InvalidDataException("Missing historical version.");
        WorkflowStore.Validate(historical);
        return historical;
    }

    internal static Workflow PrepareHistoryRestore(string path, string expectedCurrent, string revision)
    {
        if(revision==expectedCurrent) throw new InvalidOperationException("Select an older workflow version.");
        var current=WorkflowStore.ReadFile(path);
        var fullPath=Path.GetFullPath(path);
        if(current.StorageRevisions.GetValueOrDefault(fullPath)!=expectedCurrent)
            throw new IOException("The workflow has changed. Refresh its history before rolling back.");
        var restored=ReadHistorySelection(path,expectedCurrent,revision);
        restored.Id=current.Id;
        restored.FilePath=fullPath;
        restored.EncryptionIdentity=current.EncryptionIdentity;
        // The writer checks this again under its transaction in case another
        // writer raced with the version read or the confirmation dialog.
        restored.StorageRevisions[fullPath]=expectedCurrent;
        return restored;
    }

    internal static IReadOnlyList<WorkflowRevision> History(string path)
    {
        using var db=Connect(path); using var tx=db.BeginTransaction(deferred:true); var current=Document(db,tx);
        var flow=current.Document.Deserialize<Workflow>(Json)!;
        var rows=new List<WorkflowRevision>{new(current.Revision,flow.UpdatedAt.ToString("O"),flow,true)};
        using var cmd=Command(db,tx,"SELECT revision,saved_at,document,digest FROM revisions ORDER BY saved_at DESC,rowid DESC"); using var r=cmd.ExecuteReader();
        while(r.Read()) { var text=r.GetString(2); if(Hash(text)!=r.GetString(3)) throw new InvalidDataException("A historical version is damaged."); var version=JsonSerializer.Deserialize<Workflow>(text,Json)!; WorkflowStore.Validate(version); rows.Add(new(r.GetString(0),r.GetString(1),version,false)); }
        return rows;
    }
    internal static string CipherSettings(string path)
    {
        using var db=Connect(path);
        return Scalar(db,null,"PRAGMA cipher_version")+" / "+Scalar(db,null,"PRAGMA kdf_iter")+" / "+Scalar(db,null,"PRAGMA cipher_hmac_algorithm")+" / "+Scalar(db,null,"PRAGMA cipher_kdf_algorithm");
    }
    internal static void AuthorizeRecovery(string path,string password,bool remember)
    {
        try { using var db=Connect(path,password:password); Scalar(db,null,"SELECT count(*) FROM sqlite_master"); WorkflowKeys.Remember(path,password,remember); }
        catch(SqliteException) { throw new InvalidDataException("Incorrect password, or the recovery source is unreadable."); }
    }
    internal static Workflow Unlock(string path,string password,bool remember,string? schedule=null)
    {
        try
        {
            using var db=Connect(path,password:password); using var tx=db.BeginTransaction(deferred:true); var saved=Document(db,tx);
            var flow=saved.Document.Deserialize<Workflow>(Json)!; WorkflowStore.Validate(flow); tx.Commit();
            WorkflowKeys.Remember(path,password,remember,schedule);
            flow.FilePath=Path.GetFullPath(path);flow.Name=Path.GetFileNameWithoutExtension(path);flow.EncryptionIdentity=WorkflowKeys.Identity(path);flow.StorageRevisions[flow.FilePath]=saved.Revision;return flow;
        }
        catch(SqliteException) { throw new InvalidDataException("Incorrect password, or the encrypted workflow is damaged."); }
    }
    internal static void Encrypt(string path,string password,bool remember)
    {
        if(password.Length<12) throw new InvalidDataException("Use a password of at least 12 characters.");
        if(!File.Exists(path))throw new FileNotFoundException("The workflow was deleted or moved.",path);
        var oldKeys=new[]{path}.Where(WorkflowKeys.IsEncrypted).Select(WorkflowKeys.Identity).ToArray();
        var legacyKey=WorkflowKeys.IsEncrypted(path+".previous.awflow")?WorkflowKeys.Identity(path+".previous.awflow"):null;
        using var guard=new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
        var staging=path+".encrypting-"+Guid.NewGuid().ToString("N");
        try
        {
            using(var db=Connect(path,create:true))
            {
                if(string.IsNullOrEmpty(Scalar(db,null,"PRAGMA cipher_version"))) throw new InvalidOperationException("The encrypted database engine is unavailable.");
                Exec(db,null,"ATTACH DATABASE $p0 AS secured KEY $p1",staging,password);
                Exec(db,null,"SELECT sqlcipher_export('secured');");
                var containerVersion = Scalar(db, null, "PRAGMA user_version");
                if (containerVersion is not ("1" or "2" or "3")) throw new InvalidDataException("Unsupported workflow container version.");
                Exec(db,null,$"PRAGMA secured.application_id={ApplicationId}; PRAGMA secured.user_version={containerVersion};");
                Exec(db,null,"DETACH DATABASE secured;");
            }
            using(var verify=Connect(staging,password:password)) { using var tx=verify.BeginTransaction(deferred:true); Document(verify,tx); }
            File.Move(staging,path,true);
            foreach(var oldKey in oldKeys.Where(key=>key!=legacyKey))WorkflowKeys.ForgetIdentity(oldKey);
            WorkflowKeys.Remember(path,password,remember);
        }
        finally { if(File.Exists(staging))File.Delete(staging); }
    }
}
