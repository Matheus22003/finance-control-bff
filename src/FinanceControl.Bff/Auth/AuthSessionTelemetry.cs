using System.Diagnostics.Metrics;

namespace FinanceControl.Bff.Auth;

internal static class AuthSessionTelemetry
{
    private static readonly Meter Meter = new("FinanceControl.Bff.Auth");
    private static readonly Counter<long> GraceRotatedCounter =
        Meter.CreateCounter<long>("finance_control.auth.refresh.grace_rotated");
    private static readonly Counter<long> ReplayRevokedCounter =
        Meter.CreateCounter<long>("finance_control.auth.refresh.replay_revoked");

    public static void GraceRotated() => GraceRotatedCounter.Add(1);

    public static void ReplayRevoked() => ReplayRevokedCounter.Add(1);
}
