using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services.Agent.Worker;

/// <summary>
/// Something the worker needs from the person while no AutoWeaver window may be open: an approval, the answer to a
/// question, the outcome of an uncertain action, or a notice that cannot be approved at all (an action outside the
/// authorised scope that no approval can allow, e.g. a purchase above the cap). Written by the worker; read by the app
/// (or, later, the jobs website). Test processes only in this build.
/// </summary>
public sealed class AgentWorkerRequest
{
    public const string Approval = "approval", Question = "question", Uncertain = "uncertain", Notice = "notice";
    public int Schema { get; set; } = 1;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string JobId { get; set; } = "";
    public string TaskId { get; set; } = "";
    /// <summary>approval, question, uncertain or notice.</summary>
    public string Kind { get; set; } = "";
    /// <summary>A random value an answer must echo: an answer prepared for another request (or before this one existed) never matches.</summary>
    public string Nonce { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public DateTimeOffset Asked { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>One plain sentence for a notification or a list ("Approve: Click “Create account” on 127.0.0.1?").</summary>
    public string Summary { get; set; } = "";
    /// <summary>The permission engine said OutOfScope (Unattended, WhenOutOfScope = pause): the action is outside what the person authorised.</summary>
    public bool OutOfScope { get; set; }
    public AgentApprovalRecord? ApprovalRecord { get; set; }
    public string QuestionText { get; set; } = "";
    /// <summary>The uncertain action's identity (as in <see cref="AgentTask.UncertainActions"/>).</summary>
    public string UncertainKey { get; set; } = "";
}

/// <summary>The person's answer, sealed by the app with the account's seal key (the purpose "agent-worker-answer").</summary>
public sealed class AgentWorkerAnswer
{
    public int Schema { get; set; } = 1;
    public string RequestId { get; set; } = "";
    public string JobId { get; set; } = "";
    public string Nonce { get; set; } = "";
    /// <summary>Approval: ApproveOnce, ApproveSimilar, Deny, Skip. Uncertain: Happened, DidNotHappen. Question: Text. A notice has no answer.</summary>
    public string Choice { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset AnsweredAt { get; set; }
    /// <summary>app, jobs-website, check.</summary>
    public string Via { get; set; } = "app";
    public string Seal { get; set; } = "";
}

/// <summary>
/// A typed instruction from the person relayed to a worker job ("stop buying", "only UK websites", "stop", "resume"), sealed
/// by the app (the purpose "agent-worker-instruction"). The runtime applies it exactly as typed chat (its own parser and
/// policy comparison): narrowing and holds at once; a widening becomes a confirmation card, which the worker host never
/// approves (a worker job is never broader than its sealed approval: the person approves a new job instead).
/// </summary>
public sealed class AgentWorkerInstruction
{
    public int Schema { get; set; } = 1;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string JobId { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string Via { get; set; } = "app";
    public string Seal { get; set; } = "";
}

/// <summary>
/// The job's mailbox: one folder per job (requests, answers, instructions, the outcome of each request, a log). Files are
/// written atomically. An answer counts only when it is complete, names this request and job, echoes the request's nonce,
/// has a choice valid for the request, and carries a valid seal; anything else is set aside (renamed, logged) and the
/// request keeps waiting. Silence is never an answer: a request waits until it is answered or withdrawn.
/// </summary>
public sealed class AgentWorkerMailbox
{
    public const string AnswerPurpose = "agent-worker-answer", InstructionPurpose = "agent-worker-instruction";
    private static readonly JsonSerializerOptions Strict = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions Canonical = new();
    private static readonly Regex Hex32 = new("^[a-f0-9]{32}$", RegexOptions.Compiled);
    private readonly AgentWorkerSeal _seal;
    private readonly object _logGate = new();

    public string Folder { get; }
    public string JobId { get; }
    public string TaskId { get; }

    public AgentWorkerMailbox(string folder, string jobId, string taskId, AgentWorkerSeal seal)
    {
        if (!Hex32.IsMatch(jobId)) throw new ArgumentException("Invalid job id.", nameof(jobId));
        Folder = folder; JobId = jobId; TaskId = taskId; _seal = seal;
        Directory.CreateDirectory(folder);
    }

    private string RequestPath(string id) => Path.Combine(Folder, (Hex32.IsMatch(id) ? id : throw new ArgumentException("Invalid request id.")) + ".request.json");
    private string AnswerPath(string id) => Path.Combine(Folder, id + ".answer.json");
    private string ClosedPath(string id) => Path.Combine(Folder, id + ".closed.json");

    internal static void WriteAtomic(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    public void Log(string line)
    {
        lock (_logGate)
            try { BoundedAppend(Path.Combine(Folder, "mailbox.log"), $"{DateTimeOffset.UtcNow:O} {line}"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void BoundedAppend(string path, string line, long maxBytes = 2 * 1024 * 1024)
    {
        var info = new FileInfo(path);
        if (info.Exists && info.Length > maxBytes) File.Move(path, path + ".1", overwrite: true);
        File.AppendAllText(path, line.Replace("\r", " ").Replace("\n", " ") + Environment.NewLine);
    }

    /// <summary>Writes a new request (the worker side).</summary>
    public AgentWorkerRequest Ask(string kind, string summary, AgentApprovalRecord? approval = null, string question = "", string uncertainKey = "", bool outOfScope = false)
    {
        var request = new AgentWorkerRequest { JobId = JobId, TaskId = TaskId, Kind = kind, Summary = summary, ApprovalRecord = approval, QuestionText = question, UncertainKey = uncertainKey, OutOfScope = outOfScope };
        WriteAtomic(RequestPath(request.Id), JsonSerializer.Serialize(request, Indented));
        Log($"asked {kind} {request.Id}{(outOfScope ? " (outside the authorised scope)" : "")}: {summary}");
        return request;
    }

    /// <summary>One request by id, open or closed (null when there is none or it is unreadable).</summary>
    public AgentWorkerRequest? Find(string id)
    {
        if (!Hex32.IsMatch(id ?? "")) return null;
        try { return File.Exists(RequestPath(id!)) && JsonSerializer.Deserialize<AgentWorkerRequest>(File.ReadAllText(RequestPath(id!)), Strict) is { } r && r.Id == id && r.JobId == JobId ? r : null; }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    /// <summary>Requests not yet answered or withdrawn (what the app lists for the person).</summary>
    public List<AgentWorkerRequest> Open()
    {
        var open = new List<AgentWorkerRequest>();
        foreach (var file in Directory.GetFiles(Folder, "*.request.json"))
        {
            var id = Path.GetFileName(file)[..^".request.json".Length];
            if (!Hex32.IsMatch(id) || File.Exists(ClosedPath(id))) continue;
            if (Find(id) is { } r) open.Add(r);
        }
        return open.OrderBy(r => r.Asked).ToList();
    }

    /// <summary>Marks a request finished (answered, withdrawn, interrupted, stopped): it is no longer open; a later answer is ignored.</summary>
    public void Close(AgentWorkerRequest request, string outcome)
    {
        try { WriteAtomic(ClosedPath(request.Id), JsonSerializer.Serialize(new { request.Id, Outcome = outcome, At = DateTimeOffset.UtcNow }, Indented)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Log($"closed {request.Kind} {request.Id}: {outcome}");
    }

    public bool IsClosed(AgentWorkerRequest request) => File.Exists(ClosedPath(request.Id));

    public static string CanonicalAnswer(AgentWorkerAnswer answer)
    {
        var copy = JsonSerializer.Deserialize<AgentWorkerAnswer>(JsonSerializer.Serialize(answer, Canonical))!;
        copy.Seal = "";
        return JsonSerializer.Serialize(copy, Canonical);
    }

    public static string CanonicalInstruction(AgentWorkerInstruction instruction)
    {
        var copy = JsonSerializer.Deserialize<AgentWorkerInstruction>(JsonSerializer.Serialize(instruction, Canonical))!;
        copy.Seal = "";
        return JsonSerializer.Serialize(copy, Canonical);
    }

    private static bool ValidChoice(string kind, AgentWorkerAnswer a) => kind switch
    {
        AgentWorkerRequest.Approval => a.Choice is nameof(AgentApprovalChoice.ApproveOnce) or nameof(AgentApprovalChoice.ApproveSimilar) or nameof(AgentApprovalChoice.Deny) or nameof(AgentApprovalChoice.Skip),
        AgentWorkerRequest.Uncertain => a.Choice is nameof(AgentUncertainResolution.Happened) or nameof(AgentUncertainResolution.DidNotHappen),
        AgentWorkerRequest.Question => a.Choice == "Text" && a.Text.Trim().Length is > 0 and <= 4000,
        _ => false,   // a notice cannot be answered: nothing can approve what it reports
    };

    private void SetAside(string path, string what, string problem)
    {
        try { File.Move(path, path + ".rejected-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6], overwrite: false); } catch (IOException) { }
        Log($"{what} set aside: {problem}");
    }

    /// <summary>
    /// The answer to a request, when a valid one is there. An invalid answer file is set aside (renamed with the reason in
    /// the log) so the person can answer again; <paramref name="problem"/> says why.
    /// </summary>
    public AgentWorkerAnswer? TryAnswer(AgentWorkerRequest request, out string problem)
    {
        problem = "";
        var path = AnswerPath(request.Id);
        if (!File.Exists(path) || IsClosed(request)) return null;
        AgentWorkerAnswer? answer = null;
        try
        {
            var text = File.ReadAllText(path);
            if (text.Length > 64 * 1024) problem = "the answer file is too large";
            else answer = JsonSerializer.Deserialize<AgentWorkerAnswer>(text, Strict);
        }
        catch (JsonException ex) { problem = "the answer is not readable (" + AiProviders.Trim(ex.Message, 80) + ")"; }
        catch (IOException) { return null; }   // still being written: read it next time
        if (problem.Length == 0)
        {
            if (answer == null) problem = "the answer is empty";
            else if (answer.Schema != 1) problem = "unsupported answer schema";
            else if (answer.RequestId != request.Id || answer.JobId != JobId) problem = "the answer is for another request or job";
            else if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(answer.Nonce ?? ""), Encoding.UTF8.GetBytes(request.Nonce))) problem = "the answer does not carry this request's nonce";
            else if (!ValidChoice(request.Kind, answer)) problem = $"'{answer.Choice}' is not an answer to a {request.Kind} request";
            else if (answer.AnsweredAt < request.Asked.AddMinutes(-1)) problem = "the answer is older than the request";
            else if (!_seal.Verify(AnswerPurpose, CanonicalAnswer(answer), answer.Seal)) problem = "the answer's seal does not verify (not written by AutoWeaver under this Windows account)";
        }
        if (problem.Length == 0) return answer;
        SetAside(path, $"answer to {request.Kind} {request.Id}", problem);
        return null;
    }

    /// <summary>
    /// Waits for a valid answer. Never times out into an answer: it returns only with a valid, sealed answer, or throws
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled (the request is then closed as
    /// withdrawn, unless <paramref name="keepOpenOnCancel"/> says it stays open, e.g. for a job parked waiting for it).
    /// </summary>
    public async Task<AgentWorkerAnswer> WaitAsync(AgentWorkerRequest request, CancellationToken ct, TimeSpan? poll = null, Func<bool>? keepOpenOnCancel = null)
    {
        var every = poll ?? TimeSpan.FromMilliseconds(250);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (TryAnswer(request, out _) is { } answer) { Close(request, "answered: " + answer.Choice + " via " + answer.Via); return answer; }
                await Task.Delay(every, ct);
            }
        }
        catch (OperationCanceledException) { if (!IsClosed(request) && keepOpenOnCancel?.Invoke() != true) Close(request, "withdrawn"); throw; }
    }

    /// <summary>
    /// The person's side (the app, after the person pressed a button; the check's stand-in person): writes a sealed answer.
    /// Only code that holds this account's seal key can write an answer the worker accepts.
    /// </summary>
    public static void Answer(string folder, AgentWorkerRequest request, string choice, AgentWorkerSeal seal, string text = "", string via = "app")
    {
        var answer = new AgentWorkerAnswer { RequestId = request.Id, JobId = request.JobId, Nonce = request.Nonce, Choice = choice, Text = text, AnsweredAt = DateTimeOffset.UtcNow, Via = via };
        answer.Seal = seal.Sign(AnswerPurpose, CanonicalAnswer(answer));
        WriteAtomic(Path.Combine(folder, request.Id + ".answer.json"), JsonSerializer.Serialize(answer, Indented));
    }

    // ---------------------------------------------------------------- instructions from the person

    private string AppliedList => Path.Combine(Folder, "instructions-applied.txt");

    /// <summary>The person's side: writes a sealed instruction for the job.</summary>
    public static AgentWorkerInstruction SendInstruction(string folder, string jobId, string text, AgentWorkerSeal seal, string via = "app")
    {
        var instruction = new AgentWorkerInstruction { JobId = jobId, Text = text, At = DateTimeOffset.UtcNow, Via = via };
        instruction.Seal = seal.Sign(InstructionPurpose, CanonicalInstruction(instruction));
        Directory.CreateDirectory(folder);
        WriteAtomic(Path.Combine(folder, instruction.Id + ".instruction.json"), JsonSerializer.Serialize(instruction, Indented));
        return instruction;
    }

    /// <summary>
    /// Valid instructions not yet applied, oldest first. An unsealed, foreign, replayed (already applied) or unreadable one
    /// is set aside and logged; it never reaches the task.
    /// </summary>
    public List<AgentWorkerInstruction> PendingInstructions()
    {
        var applied = File.Exists(AppliedList) ? File.ReadAllLines(AppliedList).ToHashSet() : new HashSet<string>();
        var valid = new List<AgentWorkerInstruction>();
        foreach (var file in Directory.GetFiles(Folder, "*.instruction.json"))
        {
            var id = Path.GetFileName(file)[..^".instruction.json".Length];
            AgentWorkerInstruction? i = null; var problem = "";
            try
            {
                var text = File.ReadAllText(file);
                if (text.Length > 16 * 1024) problem = "the instruction file is too large";
                else i = JsonSerializer.Deserialize<AgentWorkerInstruction>(text, Strict);
            }
            catch (JsonException) { problem = "the instruction is not readable"; }
            catch (IOException) { continue; }
            if (problem.Length == 0)
            {
                if (i == null || i.Schema != 1 || i.Id != id || !Hex32.IsMatch(id)) problem = "the instruction is not valid";
                else if (i.JobId != JobId) problem = "the instruction is for another job";
                else if (i.Text.Trim().Length is 0 or > 4000) problem = "the instruction is empty or too long";
                else if (applied.Contains(i.Id)) problem = "the instruction was already applied (a replay)";
                else if (!_seal.Verify(InstructionPurpose, CanonicalInstruction(i), i.Seal)) problem = "the instruction's seal does not verify (not written by AutoWeaver under this Windows account)";
            }
            if (problem.Length > 0) { SetAside(file, "instruction " + id, problem); continue; }
            valid.Add(i!);
        }
        return valid.OrderBy(i => i.At).ToList();
    }

    /// <summary>Marks an instruction applied (it is never applied again, even if its file is copied back).</summary>
    public void MarkApplied(AgentWorkerInstruction instruction, string effect)
    {
        try
        {
            File.AppendAllText(AppliedList, instruction.Id + Environment.NewLine);
            var path = Path.Combine(Folder, instruction.Id + ".instruction.json");
            if (File.Exists(path)) File.Move(path, Path.Combine(Folder, instruction.Id + ".instruction.applied.json"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Log($"instruction {instruction.Id} applied: {AiProviders.Trim(effect, 200)}");
    }
}

/// <summary>
/// The headless <see cref="IAgentHost"/> for a worker job: every approval request the runtime makes (Ask First, or an
/// action the permission engine found OutOfScope in Unattended with WhenOutOfScope = pause) is written to the job's
/// mailbox and the task waits for the person's sealed answer, or for cancellation. It never times out into an approval
/// and never approves by silence. It decides nothing itself: the runtime asks only what
/// <see cref="AgentPermissionEngine.Decide"/> did not allow, and Stop is the runtime's own (Blocked with the reason).
/// Two worker rules: a confirmation card for WIDENING the task's permissions is always declined (a worker job never runs
/// broader than its sealed approval; the person approves a new job instead), and an answer the person gave to the same
/// request before the job was parked is used when the resumed run asks exactly the same thing again.
/// </summary>
public sealed class QueuedApprovalHost : IAgentHost
{
    public const string PausedOutsideNotice = "Paused, outside this task's permissions";
    public const string WideningDeclined = "Not changed in the background: widening a background job's permissions needs a new approval in AutoWeaver (the job never runs broader than what you approved).";
    private readonly AgentWorkerMailbox _mailbox;
    private readonly string _eventsFile;
    private readonly TimeSpan _poll;
    private readonly object _gate = new();
    private readonly List<AgentWorkerRequest> _asked = new();
    private string _lastMessage = "";
    private (AgentWorkerRequest Request, DateTimeOffset Since)? _waiting;
    private (string Notice, DateTimeOffset Since)? _pausedOutside;
    private (AgentWorkerRequest Request, AgentWorkerAnswer Answer)? _carried;
    private volatile bool _parking;

    public QueuedApprovalHost(AgentWorkerMailbox mailbox, TimeSpan? poll = null)
    {
        _mailbox = mailbox; _poll = poll ?? TimeSpan.FromMilliseconds(250);
        _eventsFile = Path.Combine(mailbox.Folder, "events.jsonl");
    }

    public Action<AgentEvent>? OnEvent { get; set; }
    public IReadOnlyList<AgentWorkerRequest> Asked { get { lock (_gate) return _asked.ToList(); } }
    public string LastMessage { get { lock (_gate) return _lastMessage; } }
    /// <summary>The approval request the task is waiting on now, and since when (null: none).</summary>
    public (AgentWorkerRequest Request, DateTimeOffset Since)? Waiting { get { lock (_gate) return _waiting; } }
    /// <summary>The runtime paused the task outside its permissions with no approve option (a spending never-rule), and since when.</summary>
    public (string Notice, DateTimeOffset Since)? PausedOutside { get { lock (_gate) return _pausedOutside; } }
    /// <summary>Approvals answered from an answer given before the job was parked.</summary>
    public int CarriedAnswersUsed { get; private set; }
    /// <summary>Widening confirmation cards declined (see <see cref="WideningDeclined"/>).</summary>
    public int WideningsDeclined { get; private set; }

    /// <summary>The runner is parking the job: the request being waited for stays open in the mailbox (it is not withdrawn).</summary>
    public void BeginParking() => _parking = true;

    /// <summary>An answer to a request from before the job was parked: used once, only if the resumed run asks exactly the same.</summary>
    public void CarryOver(AgentWorkerRequest request, AgentWorkerAnswer answer) { lock (_gate) _carried = (request, answer); }

    /// <summary>
    /// The same approval: kind, action, website, the scope sentence and out-of-scope flag all equal (the scope names the amount
    /// of an order). Opening a website (Navigate / LeaveSite) is the one exception to "the same website": its action and
    /// scope name the website opened ("Open 127.0.0.3", "opening 127.0.0.3 once"), which is what the person approved; the
    /// page it is opened from does not change it (a resumed run may reach it from another page of the task).
    /// </summary>
    internal static bool SameApproval(AgentApprovalRecord? a, AgentApprovalRecord b) =>
        a != null && a.Kind == b.Kind && a.Action == b.Action && a.Scope == b.Scope && a.OutOfScope == b.OutOfScope && a.Row == b.Row
        && (a.Website == b.Website || a.Kind is nameof(AgentActionKind.Navigate) or nameof(AgentActionKind.LeaveSite));

    private static AgentApprovalAnswer Map(AgentWorkerAnswer answer, string note) => answer.Choice switch
    {
        nameof(AgentApprovalChoice.ApproveOnce) => new AgentApprovalAnswer(AgentApprovalChoice.ApproveOnce, note),
        nameof(AgentApprovalChoice.ApproveSimilar) => new AgentApprovalAnswer(AgentApprovalChoice.ApproveSimilar, note),
        nameof(AgentApprovalChoice.Skip) => new AgentApprovalAnswer(AgentApprovalChoice.Skip, note),
        _ => new AgentApprovalAnswer(AgentApprovalChoice.Deny, note),
    };

    public async Task<AgentApprovalAnswer> RequestApprovalAsync(AgentApprovalRecord request, CancellationToken ct)
    {
        if (request.Kind == "PolicyChange")
        {
            lock (_gate) WideningsDeclined++;
            _mailbox.Ask(AgentWorkerRequest.Notice, WideningDeclined + " Requested: " + AiProviders.Trim(request.Action, 200));
            _mailbox.Log("widening declined: " + request.Action);
            return new AgentApprovalAnswer(AgentApprovalChoice.Deny, "a background job is never widened from its mailbox");
        }
        (AgentWorkerRequest Request, AgentWorkerAnswer Answer)? carried;
        lock (_gate) { carried = _carried; _carried = null; }
        if (carried is { } c)
        {
            if (SameApproval(c.Request.ApprovalRecord, request))
            {
                _mailbox.Close(c.Request, $"answered: {c.Answer.Choice} via {c.Answer.Via} (used when the resumed run asked the same again)");
                lock (_gate) { CarriedAnswersUsed++; _asked.Add(c.Request); }
                return Map(c.Answer, "answered via " + c.Answer.Via + " while the job was parked");
            }
            _mailbox.Close(c.Request, "superseded: the resumed run asked something else, so the earlier answer does not apply");
        }
        var summary = request.OutOfScope
            ? $"Outside the permissions you authorised: {request.Action}{(request.Website.Length > 0 ? " on " + request.Website : "")}. Approve once, or deny? ({AiProviders.Trim(request.Scope, 160)})"
            : $"Approve: {request.Action}{(request.Website.Length > 0 ? " on " + request.Website : "")}?";
        var queued = _mailbox.Ask(AgentWorkerRequest.Approval, summary, approval: request, outOfScope: request.OutOfScope);
        lock (_gate) { _asked.Add(queued); _waiting = (queued, DateTimeOffset.UtcNow); }
        try
        {
            var answer = await _mailbox.WaitAsync(queued, ct, _poll, keepOpenOnCancel: () => _parking);
            return Map(answer, "answered via " + answer.Via);
        }
        finally { lock (_gate) if (_waiting?.Request.Id == queued.Id) _waiting = null; }
    }

    public void Report(AgentEvent e)
    {
        lock (_gate)
        {
            if (e.Kind == AgentEventKind.Message) _lastMessage = e.Text;
            if (e.Kind == AgentEventKind.Message && e.Text.StartsWith(PausedOutsideNotice, StringComparison.Ordinal)) _pausedOutside = (e.Text, DateTimeOffset.UtcNow);
            else if (e.Kind == AgentEventKind.Instruction && e.Text.StartsWith("Resumed", StringComparison.Ordinal)) _pausedOutside = null;
        }
        try { lock (_gate) AgentWorkerMailbox.BoundedAppend(_eventsFile, JsonSerializer.Serialize(new { At = DateTimeOffset.UtcNow, Kind = e.Kind.ToString(), e.Text, e.Detail })); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { OnEvent?.Invoke(e); } catch (Exception) { }
    }
}
