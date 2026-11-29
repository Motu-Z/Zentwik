namespace Zentwik.Core.Services
{
    public sealed class BootGuardState
    {
        public bool Pending { get; set; }
        public int Failures { get; set; }
        public string? LastAttemptAt { get; set; }
        public string? BlockedAt { get; set; }
    }

    public readonly record struct BootGuardSnapshot(bool Blocked, int Failures, bool RecoveredFromCrash);

    public readonly record struct BootGuardStatus(int Failures, bool Blocked, string? LastAttemptAt, string? BlockedAt);

    public static class BootGuard
    {
        public const int MaxConsecutiveFailures = 3;
    }
}
