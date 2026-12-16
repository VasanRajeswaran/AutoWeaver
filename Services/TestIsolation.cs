using System.IO;

namespace AutoWeaver.Services;

/// <summary>
/// Keeps every check, self-test and simulation away from real data. A process is a test process when its command
/// line names a check or self-test, or when it was started by one (AW_TEST_ROOT is inherited by child processes).
/// A test process gets its own data folder and engines folder under a temporary root; it can never resolve the real
/// ones. The real VPN configurations and browser settings are copied in (read-only use of the originals) because the
/// VPN checks need them; the copies are removed when the owning process ends.
/// </summary>
public static class TestIsolation
{
    public const string RootVariable = "AW_TEST_ROOT";
    private static readonly object Gate = new();
    private static bool _decided, _active, _owner;
    private static string? _root;

    /// <summary>The pure rule: is this command line (or inherited environment) a test?</summary>
    public static bool IsTest(IEnumerable<string> args, string? inheritedRoot) =>
        !string.IsNullOrWhiteSpace(inheritedRoot) || args.Any(a => a.Contains("check", StringComparison.OrdinalIgnoreCase) || a.Contains("self-test", StringComparison.OrdinalIgnoreCase) || a == "--ui-benchmark" || a == TestRootArgument);

    /// <summary>
    /// For a process started by Task Scheduler in a controlled test (which cannot pass environment variables): names the
    /// test root on the command line. Honoured only when that folder carries <see cref="TestRootMarker"/>; otherwise the
    /// process is still a test process, with a fresh temporary root. Either way it can never reach the real folders.
    /// </summary>
    public const string TestRootArgument = "--test-root", TestRootMarker = "aw-test-root.flag";
    public const string EnginesReadOnlyVariable = "AW_ENGINES_READONLY", TestFirewallGroup = "AutoWeaver Isolation TEST";

    /// <summary>
    /// A check that must exercise the INSTALLED engines (the kill switch installer's leak checks) without changing them:
    /// AW_ENGINES_DIR names the real engines folder and AW_ENGINES_READONLY=1. The engine store then refuses every write
    /// (manifest, activation, rollback, collection, update lock). Only ever honoured in a test process.
    /// </summary>
    public static bool EnginesReadOnly => Active && Environment.GetEnvironmentVariable(EnginesReadOnlyVariable) == "1";

    /// <summary>
    /// The pure path rule: an explicit folder wins; a test process uses <paramref name="testRoot"/>\<paramref name="name"/>;
    /// only a normal process gets the real folder. A test process whose result would be the real folder is an error.
    /// </summary>
    public static string Resolve(string real, string name, bool test, string? testRoot, string? explicitFolder)
    {
        var chosen = !string.IsNullOrWhiteSpace(explicitFolder) ? explicitFolder!
            : test ? Path.Combine(testRoot ?? throw new InvalidOperationException("A test process has no test folder."), name) : real;
        if (test && Same(chosen, real)) throw new InvalidOperationException($"A test process must never use the real {name} folder ({real}).");
        return chosen;
    }
    private static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    public static bool Active { get { Decide(); return _active; } }
    /// <summary>This process tree's temporary root (null outside tests).</summary>
    public static string? Root { get { Decide(); return _root; } }

    /// <summary>
    /// Live checks only: the AI route of a test process when its browser must reach a local test site directly. It is
    /// the parent check's verified VPN tunnel (a loopback gateway), so AI requests never leave unprotected.
    /// </summary>
    public static Uri? AiRouteForLiveChecks => Active && Environment.GetEnvironmentVariable("AW_TEST_AI_PROXY") is { Length: > 0 } p && Uri.TryCreate(p, UriKind.Absolute, out var u) && u.IsLoopback ? u : null;

    /// <summary>
    /// For long-lived test processes (a test worker): false once the process that created this test root has ended,
    /// so nothing started by a check outlives it. The owner's id is part of the root's name (aw-test-PID-…).
    /// </summary>
    public static bool OwnerAlive() => !Active || Root is not { } root || OwnerAlive(root, StartedUtc);

    /// <summary>
    /// The owner is alive when a process with its id exists AND started before the test root was created: once the
    /// check has ended, Windows may give its id to an unrelated, newer process, which must not keep the worker alive.
    /// </summary>
    public static bool OwnerAlive(string root, Func<int, DateTime?> startedUtc)
    {
        var match = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), @"^aw-test-(\d+)-");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var owner) || owner == Environment.ProcessId) return true;
        if (startedUtc(owner) is not { } started) return false;
        var created = Directory.Exists(root) ? Directory.GetCreationTimeUtc(root) : DateTime.MaxValue;
        return started <= created.AddSeconds(2);
    }

    /// <summary>When a process started (UTC); null when it does not exist. Unknown (not readable) counts as "long ago".</summary>
    public static DateTime? StartedUtc(int id)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById(id); return process.HasExited ? null : process.StartTime.ToUniversalTime(); }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return DateTime.MinValue; }
    }

    private static void Decide()
    {
        if (_decided) return;
        lock (Gate)
        {
            if (_decided) return;
            var inherited = Environment.GetEnvironmentVariable(RootVariable);
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            var named = Array.IndexOf(args, TestRootArgument);
            if (string.IsNullOrWhiteSpace(inherited) && named >= 0 && named + 1 < args.Length
                && File.Exists(Path.Combine(args[named + 1], TestRootMarker)))
            {
                inherited = Path.GetFullPath(args[named + 1]);
                Environment.SetEnvironmentVariable(RootVariable, inherited);
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AW_FIREWALL_GROUP"))) Environment.SetEnvironmentVariable("AW_FIREWALL_GROUP", TestFirewallGroup);
            }
            _active = IsTest(args, inherited);
            if (_active)
            {
                _owner = string.IsNullOrWhiteSpace(inherited);
                _root = _owner ? Path.Combine(Path.GetTempPath(), $"aw-test-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}") : inherited;
                Directory.CreateDirectory(_root!);
                Environment.SetEnvironmentVariable(RootVariable, _root);   // child processes share this root
                if (_owner) AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(_root!, true); } catch { } };
            }
            _decided = true;
        }
    }

    /// <summary>The data folder for this process: the real one, or the test copy (seeded once from the real one).</summary>
    public static string DataFolder(string real)
    {
        var folder = Resolve(real, "Data", Active, Root, Environment.GetEnvironmentVariable("AW_DATA_DIR"));
        if (Active && !Directory.Exists(folder)) Seed(real, folder);
        return folder;
    }

    public static string EnginesFolder(string real)
    {
        var named = Environment.GetEnvironmentVariable("AW_ENGINES_DIR");
        if (EnginesReadOnly && !string.IsNullOrWhiteSpace(named) && Same(named, real)) return real;   // read-only use (see EnginesReadOnly)
        return Resolve(real, "Engines", Active, Root, named);
    }

    /// <summary>Copies what the VPN checks need (never written back): the encrypted VPN configurations and browser settings.</summary>
    private static void Seed(string real, string folder)
    {
        Directory.CreateDirectory(folder);
        try
        {
            var settings = Path.Combine(real, "browser-settings.json");
            if (File.Exists(settings)) File.Copy(settings, Path.Combine(folder, "browser-settings.json"));
            // The owner's AI Completion Agents (keys stay DPAPI-encrypted), under another name: only the live checks
            // read it; ordinary checks keep their own agents.
            var agents = Path.Combine(real, "ai-completion-agents.json");
            if (File.Exists(agents)) File.Copy(agents, Path.Combine(folder, "ai-completion-agents.real.json"));
            var profiles = Path.Combine(real, "VpnProfiles");
            if (!Directory.Exists(profiles)) return;
            foreach (var file in Directory.GetFiles(profiles, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(folder, "VpnProfiles", Path.GetRelativePath(profiles, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a check without VPN data still runs its offline parts */ }
    }

    /// <summary>For operations that must never run from a test (real scheduled tasks, production firewall rules, real updates).</summary>
    public static void RefuseInTests(string what)
    {
        if (Active) throw new InvalidOperationException($"Refused in a test process: {what}.");
    }
}
