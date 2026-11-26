using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>One exported schedule, optionally with the workflow it belongs to.</summary>
public sealed class WeaverItem
{
    public WorkflowSchedule Schedule { get; set; } = new();
    public Workflow? Workflow { get; set; }
}

public sealed class WeaverPackage
{
    public int Version { get; set; } = 1;
    public DateTimeOffset ExportedAt { get; set; }
    public List<WeaverItem> Items { get; set; } = new();
}

/// <summary>The file needs a password that was not given, or the given one is wrong.</summary>
public sealed class WeaverPasswordException(string message) : Exception(message);

/// <summary>
/// AutoWeaver's own schedule file (.weaver): schedule settings, optionally with their workflows, compressed
/// and encrypted with AES-256-GCM. Without a password the key is built into AutoWeaver, so the file cannot
/// be opened or edited in other programs but any copy of AutoWeaver can import it. With a password the key
/// is derived from it and the file is useless without it. Any change to the file is detected on import.
/// </summary>
public static class WeaverFile
{
    public const string Extension = ".weaver";
    public const string DialogFilter = "AutoWeaver schedules (*.weaver)|*.weaver";
    private const int MaximumBytes = 64 * 1024 * 1024, Iterations = 210_000;
    private static readonly byte[] Magic = "WEAVER"u8.ToArray();
    private static readonly byte[] BuiltInKey = SHA256.HashData("AutoWeaver/.weaver/v1/5d1c0b7e-9a3f-4f4e-8a55-2f6c1e7d9b42"u8.ToArray());
    private static readonly JsonSerializerOptions Json = new()
    { PropertyNameCaseInsensitive = true, MaxDepth = 64, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) } };

    /// <summary>A copy holding only what the user configured: no run times, history, pause reason or on/off state.</summary>
    public static WorkflowSchedule SettingsOnly(WorkflowSchedule schedule) => new()
    {
        Id = schedule.Id, WorkflowId = schedule.WorkflowId, WorkflowName = schedule.WorkflowName, Enabled = false, Unattended = true,
        Mode = schedule.Mode, Recurrence = schedule.Recurrence, Weekdays = schedule.Weekdays.ToList(), SpecificDate = schedule.SpecificDate,
        MinimumGapMinutes = schedule.MinimumGapMinutes, ReserveMinutes = schedule.ReserveMinutes, Retries = schedule.Retries, EndDate = schedule.EndDate, RunSkippedTimesAfterClockChange = schedule.RunSkippedTimesAfterClockChange, FixedTimes = schedule.FixedTimes.ToList(),
        RunsPerDay = schedule.RunsPerDay, StartTime = schedule.StartTime, EndTime = schedule.EndTime,
        Days = schedule.Days.Select(rule => new ScheduleDayRule { Day = rule.Day, Mode = rule.Mode, RunsMin = rule.RunsMin, RunsMax = rule.RunsMax, StartTime = rule.StartTime, EndTime = rule.EndTime, FixedTimes = rule.FixedTimes.ToList() }).ToList(),
        // AI Recovery settings are portable except the agent, which exists only on this computer (the default agent is used there).
        AiRecovery = schedule.AiRecovery == null ? null : PortableAiRecovery(schedule.AiRecovery),
    };

    private static AiRecoverySettings PortableAiRecovery(AiRecoverySettings settings)
    {
        var copy = JsonSerializer.Deserialize<AiRecoverySettings>(JsonSerializer.Serialize(settings))!;
        copy.AgentId = "";
        return copy;
    }

    public static byte[] Pack(IEnumerable<WeaverItem> items, string? password = null)
    {
        var package = new WeaverPackage { ExportedAt = DateTimeOffset.UtcNow, Items = items.Select(item => new WeaverItem { Schedule = SettingsOnly(item.Schedule), Workflow = item.Workflow }).ToList() };
        Validate(package);
        byte[] plain;
        using (var buffer = new MemoryStream())
        {
            using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true)) JsonSerializer.Serialize(gzip, package, Json);
            plain = buffer.ToArray();
        }
        var protect = !string.IsNullOrEmpty(password);
        var header = Magic.Concat(new byte[] { 1, (byte)(protect ? 1 : 0) }).ToArray();
        var salt = protect ? RandomNumberGenerator.GetBytes(16) : [];
        var key = protect ? DeriveKey(password!, salt) : BuiltInKey;
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length]; var tag = new byte[16];
        try { using var aes = new AesGcm(key, 16); aes.Encrypt(nonce, plain, cipher, tag, header); }
        finally { CryptographicOperations.ZeroMemory(plain); if (protect) CryptographicOperations.ZeroMemory(key); }
        return [.. header, .. salt, .. nonce, .. tag, .. cipher];
    }

    public static bool IsPasswordProtected(ReadOnlySpan<byte> data) => HasHeader(data) && (data[7] & 1) == 1;

    public static WeaverPackage Unpack(byte[] data, string? password = null)
    {
        if (data.Length > MaximumBytes) throw new InvalidDataException("This .weaver file is too large.");
        if (!HasHeader(data)) throw new InvalidDataException("This is not an AutoWeaver .weaver file.");
        if (data[6] != 1 || data[7] > 1) throw new InvalidDataException("This .weaver file was made by a newer AutoWeaver. Update AutoWeaver to import it.");
        var protect = data[7] == 1;
        if (protect && string.IsNullOrEmpty(password)) throw new WeaverPasswordException("This file is protected with a password.");
        var offset = 8; var saltLength = protect ? 16 : 0;
        if (data.Length < offset + saltLength + 12 + 16) throw new InvalidDataException("This .weaver file is incomplete.");
        var salt = data.AsSpan(offset, saltLength).ToArray(); offset += saltLength;
        var nonce = data.AsSpan(offset, 12); offset += 12;
        var tag = data.AsSpan(offset, 16); offset += 16;
        var cipher = data.AsSpan(offset);
        var key = protect ? DeriveKey(password!, salt) : BuiltInKey;
        var plain = new byte[cipher.Length];
        try
        {
            try { using var aes = new AesGcm(key, 16); aes.Decrypt(nonce, cipher, tag, plain, data.AsSpan(0, 8)); }
            catch (CryptographicException)
            {
                if (protect) throw new WeaverPasswordException("That password does not open this file.");
                throw new InvalidDataException("This .weaver file is damaged or was changed after it was exported.");
            }
            WeaverPackage package;
            try
            {
                using var gzip = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress);
                using var bounded = new MemoryStream();
                var chunk = new byte[81920]; int read;
                while ((read = gzip.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (bounded.Length + read > MaximumBytes) throw new InvalidDataException("This .weaver file expands beyond the size limit.");
                    bounded.Write(chunk, 0, read);
                }
                package = JsonSerializer.Deserialize<WeaverPackage>(bounded.ToArray(), Json) ?? throw new InvalidDataException("This .weaver file is empty.");
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException) { throw new InvalidDataException("This .weaver file could not be read: " + ex.Message); }
            Validate(package);
            foreach (var item in package.Items) item.Schedule = SettingsOnly(item.Schedule); // Never trust run state from a file.
            return package;
        }
        finally { CryptographicOperations.ZeroMemory(plain); if (protect) CryptographicOperations.ZeroMemory(key); }
    }

    private static bool HasHeader(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..6].SequenceEqual(Magic);

    private static byte[] DeriveKey(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);

    private static void Validate(WeaverPackage package)
    {
        if (package.Version != 1 || package.Items == null || package.Items.Count is < 1 or > 1000) throw new InvalidDataException("A .weaver file holds between 1 and 1,000 schedules.");
        var workflows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in package.Items)
        {
            if (item?.Schedule == null) throw new InvalidDataException("A schedule in this file is missing.");
            ScheduleStore.Validate(item.Schedule);
            if (!workflows.Add(Guid.Parse(item.Schedule.WorkflowId).ToString("N"))) throw new InvalidDataException("This file lists two schedules for the same workflow.");
            if (item.Workflow == null) continue;
            WorkflowStore.Validate(item.Workflow);
            if (!Guid.TryParse(item.Workflow.Id, out var workflowId) || workflowId != Guid.Parse(item.Schedule.WorkflowId))
                throw new InvalidDataException("A schedule in this file does not match its workflow.");
        }
    }
}
