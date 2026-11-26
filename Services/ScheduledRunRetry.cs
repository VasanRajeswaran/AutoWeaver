using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// A scheduled claim owns one initial attempt and up to its schedule's retry count of immediate restarts.
/// Each workflow's schedule sets the count (0–10); a schedule that never set one gets three.
/// </summary>
public static class ScheduledRunRetry
{
    public const int DefaultRetries = 3;
    public const int MaximumRetries = 10;
    public const int DefaultAttempts = DefaultRetries + 1;

    /// <summary>The retry count a schedule uses: its own setting, or three when it has none.</summary>
    public static int RetriesOf(WorkflowSchedule? schedule) =>
        schedule?.Retries is int retries ? Math.Clamp(retries, 0, MaximumRetries) : DefaultRetries;

    /// <summary>The initial attempt plus the retries.</summary>
    public static int AttemptsOf(WorkflowSchedule? schedule) => RetriesOf(schedule) + 1;

    /// <summary>A saved attempt budget (0 = from before budgets were saved) as a usable count.</summary>
    public static int Normalize(int attempts) => attempts <= 0 ? DefaultAttempts : Math.Clamp(attempts, 1, MaximumRetries + 1);

    /// <summary>"after 4 attempts (3 retries)", "after 1 attempt (no retries)".</summary>
    public static string Describe(int attempts) =>
        attempts <= 1 ? "after 1 attempt (no retries)" : $"after {attempts} attempts ({attempts - 1} {(attempts == 2 ? "retry" : "retries")})";

    public static Task RunAsync(Func<int, CancellationToken, Task<bool>> attempt, CancellationToken stop) =>
        RunAsync(DefaultAttempts, attempt, stop);

    // The callback must finish disposing its browser/tunnel before returning a retry request.
    // On the last attempt it records a terminal result instead of requesting another retry.
    public static async Task RunAsync(int maximumAttempts, Func<int, CancellationToken, Task<bool>> attempt, CancellationToken stop)
    {
        maximumAttempts = Normalize(maximumAttempts);
        for (var number = 1; number <= maximumAttempts; number++)
        {
            stop.ThrowIfCancellationRequested();
            if (!await attempt(number, stop)) return;
        }
        throw new InvalidOperationException("The scheduled retry budget was exhausted without a final result.");
    }
}
