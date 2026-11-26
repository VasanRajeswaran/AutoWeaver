using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace AutoWeaver.Services;

/// <summary>
/// 0.20.4 (security review): whether a file or folder can be changed only by administrators. The kill switch's sync
/// task runs AutoWeaver.exe as SYSTEM every minute; if anyone else could replace that file, add a DLL beside it, rename
/// its folder or any folder above it, or change their permissions, they could run code as SYSTEM. So Install refuses
/// unless every one of those is administrator-only, and the SYSTEM task checks the same before it acts.
///
/// Rules (fail closed: anything unreadable is a problem):
/// <list type="bullet">
/// <item>Trusted principals: SYSTEM, Administrators, TrustedInstaller. Everyone else (the signed-in user, Users,
/// Authenticated Users, Everyone, service accounts, app packages) is untrusted.</item>
/// <item>Each object's owner must be trusted (an owner can always rewrite the permissions).</item>
/// <item>A file (the executable and every file of its folder tree): no untrusted write, append, delete, permission or
/// ownership right.</item>
/// <item>A folder of the install tree: no untrusted right to add files or folders, delete children, delete it, or change
/// its permissions or owner.</item>
/// <item>Each folder above it, up to the drive root: no untrusted right to delete it (except the root), delete its
/// children, or change its permissions or owner (adding a NEW folder to C:\ is fine: it cannot replace an existing one).</item>
/// <item>No path component may be a junction or symbolic link.</item>
/// <item>Deny entries are ignored (that can only make the check stricter), and inherit-only entries do not apply to the
/// object itself.</item>
/// </list>
/// </summary>
public static class AdminOnlyLocation
{
    public sealed record Ace(string Sid, int Rights, bool Allow, bool InheritOnly);
    public sealed record Security(string? OwnerSid, IReadOnlyList<Ace> Aces, bool ReparsePoint);

    /// <summary>Reads an object's owner, access entries and reparse flag; null when it cannot be read.</summary>
    public interface ISecurityReader
    {
        Security? Read(string path, bool directory);
        IEnumerable<string> Directories(string root);
        IEnumerable<string> Files(string root, bool recursive);
    }

    public const string SystemSid = "S-1-5-18";
    public const string AdministratorsSid = "S-1-5-32-544";
    public const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private static readonly HashSet<string> Trusted = new(StringComparer.OrdinalIgnoreCase) { SystemSid, AdministratorsSid, TrustedInstallerSid };

    // Access mask bits (winnt.h). Files: 0x2 write data, 0x4 append. Folders: 0x2 add file, 0x4 add subfolder, 0x40 delete child.
    private const int WriteData = 0x2, AppendData = 0x4, DeleteChild = 0x40, Delete = 0x10000, WriteDac = 0x40000, WriteOwner = 0x80000;
    private const int GenericAll = 0x10000000, GenericWrite = 0x40000000;
    private const int FileWrite = WriteData | AppendData | Delete | WriteDac | WriteOwner | GenericAll | GenericWrite;
    private const int TreeFolderWrite = WriteData | AppendData | DeleteChild | Delete | WriteDac | WriteOwner | GenericAll | GenericWrite;
    private const int AncestorWrite = DeleteChild | Delete | WriteDac | WriteOwner | GenericAll;
    /// <summary>Above this many files and folders the tree is not checked (refused): an install folder is far smaller.</summary>
    public const int MaximumEntries = 50_000;

    /// <summary>
    /// Problems that let a non-administrator change <paramref name="executable"/> or what it loads: empty when the
    /// executable, its folder tree and every folder above it are administrator-only. <paramref name="wholeTree"/> checks
    /// every file and folder below the executable's folder (Install). Otherwise (the per-minute SYSTEM check, 0.20.5):
    /// every folder of the tree, every file beside the executable, and every file below it that Windows or .NET can load
    /// or run (<see cref="IsCode"/>: satellite resource assemblies in the culture folders, native libraries under
    /// runtimes, the bundled driver). Before 0.20.5 the quick check saw only the top folder's own files, so a culture
    /// folder made writable later (for example de\, whose resource assemblies a German-language SYSTEM account loads) was
    /// noticed only at the next Install. Folders are few (about 40 in a release), so this costs a few hundred permission
    /// reads, not the whole tree's.
    /// </summary>
    public static List<string> ExecutableProblems(string executable, ISecurityReader reader, bool wholeTree = true)
    {
        var problems = new List<string>();
        string full;
        try { full = Path.GetFullPath(executable); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return ["the path is not valid: " + executable]; }
        var folder = Path.GetDirectoryName(full);
        if (folder == null) return ["the path has no folder: " + full];
        CheckObject(full, directory: false, FileWrite, reader, problems);
        CheckObject(folder, directory: true, TreeFolderWrite, reader, problems);
        try
        {
            var entries = 0;
            // Every folder of the tree in both modes: a folder users can add files to is enough to plant a DLL.
            foreach (var d in reader.Directories(folder))
            {
                if (++entries > MaximumEntries) { problems.Add($"more than {MaximumEntries} files under {folder}: too many to verify"); return problems; }
                CheckObject(d, directory: true, TreeFolderWrite, reader, problems);
            }
            foreach (var f in reader.Files(folder, recursive: true))
            {
                if (++entries > MaximumEntries) { problems.Add($"more than {MaximumEntries} files under {folder}: too many to verify"); return problems; }
                if (string.Equals(f, full, StringComparison.OrdinalIgnoreCase)) continue;
                if (wholeTree || IsCode(f) || string.Equals(Path.GetDirectoryName(f), folder, StringComparison.OrdinalIgnoreCase))
                    CheckObject(f, directory: false, FileWrite, reader, problems);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { problems.Add($"the files under {folder} could not be listed ({ex.Message})"); }
        CheckAncestors(folder, reader, problems);
        return problems.Distinct().Take(12).ToList();
    }

    /// <summary>Files below the install folder that the SYSTEM sync (or a program it starts) can load or run.</summary>
    public static bool IsCode(string path) => Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe" or ".winmd" or ".json" or ".config" or ".manifest" or ".ps1" or ".psm1" or ".cmd" or ".bat";

    /// <summary>Problems that let a non-administrator change <paramref name="folder"/> or what is in it (the SYSTEM task's own state folder).</summary>
    public static List<string> FolderProblems(string folder, ISecurityReader reader)
    {
        var problems = new List<string>();
        var full = Path.GetFullPath(folder);
        CheckObject(full, directory: true, TreeFolderWrite, reader, problems);
        try { foreach (var f in reader.Files(full, recursive: true).Take(MaximumEntries)) CheckObject(f, directory: false, FileWrite, reader, problems); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { problems.Add($"the files in {full} could not be listed ({ex.Message})"); }
        CheckAncestors(full, reader, problems);
        return problems.Distinct().Take(12).ToList();
    }

    /// <summary>Whether any component of <paramref name="path"/> (that exists) is a junction or symbolic link.</summary>
    public static string? RedirectedComponent(string path, ISecurityReader reader)
    {
        for (var at = Path.GetFullPath(path); at != null; at = Path.GetDirectoryName(at))
            if ((Directory.Exists(at) || File.Exists(at)) && reader.Read(at, Directory.Exists(at)) is { ReparsePoint: true }) return at;
        return null;
    }

    private static void CheckAncestors(string folder, ISecurityReader reader, List<string> problems)
    {
        for (var parent = Path.GetDirectoryName(folder); parent != null; parent = Path.GetDirectoryName(parent))
        {
            var root = Path.GetDirectoryName(parent) == null;
            CheckObject(parent, directory: true, root ? AncestorWrite & ~Delete : AncestorWrite, reader, problems);
        }
    }

    private static void CheckObject(string path, bool directory, int dangerous, ISecurityReader reader, List<string> problems)
    {
        var security = reader.Read(path, directory);
        if (security == null) { problems.Add($"the permissions of {path} could not be read"); return; }
        if (security.ReparsePoint) problems.Add($"{path} is a junction or link (it could be pointed somewhere else)");
        if (security.OwnerSid == null || !Trusted.Contains(security.OwnerSid)) problems.Add($"{path} is owned by {Describe(security.OwnerSid)} (owners can change its permissions)");
        foreach (var ace in security.Aces)
            if (ace.Allow && !ace.InheritOnly && !Trusted.Contains(ace.Sid) && (ace.Rights & dangerous) != 0)
                problems.Add($"{Describe(ace.Sid)} can change {path}");
    }

    /// <summary>An account name for a SID where Windows knows it (for the message only).</summary>
    public static Func<string?, string> Describe { get; set; } = sid =>
    {
        if (sid == null) return "an unknown account";
        try { return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; }
        catch (SystemException) { return sid; }
    };

    /// <summary>The plain-English refusal for Install and the per-minute check.</summary>
    public static string Refusal(string executable, IReadOnlyList<string> problems) =>
        $"AutoWeaver.exe must be in a folder only administrators can change, because Windows would run it as SYSTEM every minute. " +
        $"Here {problems[0]}{(problems.Count > 1 ? $" (and {problems.Count - 1} more)" : "")}. " +
        $"Fix: move the whole AutoWeaver folder to C:\\Program Files\\AutoWeaver (or another folder only administrators can change), then open AutoWeaver from there and install again.";

    /// <summary>The real reader (Windows security descriptors; read-only).</summary>
    public sealed class WindowsReader : ISecurityReader
    {
        public Security? Read(string path, bool directory)
        {
            try
            {
                FileSystemSecurity security = directory
                    ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                    : new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                var owner = security.GetOwner(typeof(SecurityIdentifier))?.Value;
                var aces = new List<Ace>();
                foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                    aces.Add(new(rule.IdentityReference.Value, (int)rule.FileSystemRights, rule.AccessControlType == AccessControlType.Allow, (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0));
                var attributes = File.GetAttributes(path);
                return new(owner, aces, (attributes & FileAttributes.ReparsePoint) != 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or ArgumentException) { return null; }
        }
        // Junctions are not followed (they are reported by Read instead), and an unreadable folder throws (fail closed).
        private static readonly EnumerationOptions Walk = new() { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };
        public IEnumerable<string> Directories(string root) => Directory.EnumerateDirectories(root, "*", Walk);
        private static readonly EnumerationOptions Top = new() { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false };
        public IEnumerable<string> Files(string root, bool recursive) => Directory.EnumerateFiles(root, "*", recursive ? Walk : Top);
    }
}

/// <summary>
/// 0.20.5: a directory walk that cannot be redirected while it runs (the time-of-check/time-of-use window between the
/// SYSTEM sync's junction check and its walk of the user-writable engines folder, STABILITY-FINDINGS 0.20.4 section 6).
/// <list type="bullet">
/// <item>Every folder is opened as a handle that never follows a junction or link (FILE_FLAG_OPEN_REPARSE_POINT) and that
/// cannot be renamed or deleted while it is held (no FILE_SHARE_DELETE). The handles of the whole path from the root to
/// the folder being read are held until it has been read.</item>
/// <item>The root's real location is read back from its handle (GetFinalPathNameByHandle) and must be the path asked for,
/// so a junction anywhere above it is refused.</item>
/// <item>A folder's entries are listed from its handle (GetFileInformationByHandleEx), not by path, so what is listed is
/// exactly the folder that was checked. A subfolder is opened by path and must have the file ID its parent listed: a path
/// that resolves elsewhere (something above was swapped) fails the walk.</item>
/// <item>Junctions and links (files or folders) are skipped, never followed, as before. Anything unreadable throws:
/// the caller fails closed (the sync refuses rather than protecting fewer programs).</item>
/// </list>
/// </summary>
public static class PinnedWalk
{
    /// <summary>Above this many entries the walk is refused (an engines folder holds a few thousand).</summary>
    public const int MaximumEntries = 200_000;

    /// <summary>The full paths of the files below <paramref name="root"/> (recursively) whose name matches. Throws when the walk cannot be trusted.</summary>
    public static List<string> Files(string root, Func<string, bool> nameMatches)
    {
        var full = Path.GetFullPath(root).TrimEnd('\\');
        if (full.EndsWith(':')) full += "\\";
        using var pin = Pin.Open(full, expectedId: null) ?? throw new IOException($"{full} is a junction or link (it could point anywhere). Nothing was read.");
        var final = pin.FinalPath();
        if (!SamePath(final, full) && !SamePath(final, LongPath(full)))
            throw new IOException($"{full} resolves to {final}: a junction or link in its path. Nothing was read.");
        var result = new List<string>();
        var entries = 0;
        Walk(full, pin, nameMatches, result, ref entries);
        return result;
    }

    private static void Walk(string folder, Pin pin, Func<string, bool> nameMatches, List<string> result, ref int entries)
    {
        foreach (var (name, attributes, id) in pin.List())
        {
            if (++entries > MaximumEntries) throw new IOException($"more than {MaximumEntries} entries under {folder}: too many to read safely");
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;   // never followed
            var path = folder.EndsWith('\\') ? folder + name : folder + "\\" + name;
            if ((attributes & FileAttributes.Directory) == 0) { if (nameMatches(name)) result.Add(path); continue; }
            using var child = Pin.Open(path, id);
            if (child != null) Walk(path, child, nameMatches, result, ref entries);   // null: it became a junction meanwhile (skipped)
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static string LongPath(string path)
    {
        var buffer = new char[32768];
        var length = GetLongPathNameW(path, buffer, buffer.Length);
        return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : path;
    }

    /// <summary>An open folder handle: not following links, not renamable or deletable while held.</summary>
    private sealed class Pin : IDisposable
    {
        private readonly SafeFileHandle _handle;
        private Pin(SafeFileHandle handle) => _handle = handle;
        public void Dispose() => _handle.Dispose();

        /// <summary>Null when <paramref name="path"/> is a junction or link; throws when it cannot be opened, is not a folder, or is not the entry its parent listed.</summary>
        public static Pin? Open(string path, long? expectedId)
        {
            const uint ListDirectory = 0x1, ReadAttributes = 0x80, Synchronize = 0x100000;
            const uint ShareRead = 0x1, ShareWrite = 0x2, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
            var handle = CreateFileW(LongPrefix(path), ListDirectory | ReadAttributes | Synchronize, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new IOException($"{path} could not be opened (error {error})"); }
            if (!GetFileInformationByHandle(handle, out var info)) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new IOException($"{path} could not be read (error {error})"); }
            var attributes = (FileAttributes)info.Attributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0) { handle.Dispose(); return null; }
            if ((attributes & FileAttributes.Directory) == 0) { handle.Dispose(); throw new IOException($"{path} is not a folder any more"); }
            var id = ((long)info.IndexHigh << 32) | info.IndexLow;
            if (expectedId is { } expected && expected != 0 && id != 0 && expected != id) { handle.Dispose(); throw new IOException($"{path} changed while it was being read"); }
            return new Pin(handle);
        }

        private static string LongPrefix(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? (path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\UNC\" + path[2..]) : @"\\?\" + path;

        public string FinalPath()
        {
            var buffer = new char[32768];
            var length = GetFinalPathNameByHandleW(_handle, buffer, (uint)buffer.Length, 0 /* FILE_NAME_NORMALIZED | VOLUME_NAME_DOS */);
            if (length == 0 || length >= buffer.Length) throw new IOException("the folder's real location could not be read (error " + Marshal.GetLastWin32Error() + ")");
            var text = new string(buffer, 0, (int)length);
            return text.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + text[8..] : text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
        }

        /// <summary>The folder's entries (name, attributes, file ID), read from the handle (FILE_ID_BOTH_DIR_INFO).</summary>
        public List<(string Name, FileAttributes Attributes, long Id)> List()
        {
            const int RestartClass = 11 /* FileIdBothDirectoryRestartInfo */, NextClass = 10 /* FileIdBothDirectoryInfo */, NoMoreFiles = 18, Size = 64 * 1024;
            var list = new List<(string, FileAttributes, long)>();
            var buffer = Marshal.AllocHGlobal(Size);
            try
            {
                for (var first = true; ; first = false)
                {
                    if (!GetFileInformationByHandleEx(_handle, first ? RestartClass : NextClass, buffer, Size))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == NoMoreFiles) break;
                        throw new IOException("a folder could not be listed (error " + error + ")");
                    }
                    for (var at = buffer; ; )
                    {
                        // FILE_ID_BOTH_DIR_INFO: NextEntryOffset 0, FileAttributes 56, FileNameLength 60 (bytes), FileId 96, FileName 104.
                        var next = Marshal.ReadInt32(at);
                        var attributes = (FileAttributes)Marshal.ReadInt32(at + 56);
                        var nameBytes = Marshal.ReadInt32(at + 60);
                        var id = Marshal.ReadInt64(at + 96);
                        var name = Marshal.PtrToStringUni(at + 104, nameBytes / 2);
                        if (name is not ("." or "..")) list.Add((name, attributes, id));
                        if (next == 0) break;
                        at += next;
                    }
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return list;
        }
    }

    /// <summary>BY_HANDLE_FILE_INFORMATION (FILETIMEs as two 32-bit halves: the native struct is 4-byte aligned).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes;
        public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, IntPtr buffer, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, char[] buffer, uint size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string path, char[] buffer, int size);
}
