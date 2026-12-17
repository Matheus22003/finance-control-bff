using System.Text.Json;
using System.Security.Cryptography;

namespace FinanceControl.Bff.Provisioning;

// The protected host operator owns this persistent directory. Never place it on the
// container's writable layer or remove an operation's tombstones during rollback.
internal static class QaProductionGate
{
    internal sealed record Approval(Guid OperationId, DateTimeOffset ExpiresAt, string TargetEmail, string Origin);

    internal static Approval? Read(QaProvisioningOptions options, DateTimeOffset now)
    {
        if (!options.Enabled || !options.HasValidTargetEmail || !options.HasValidPublicBaseUrl ||
            string.IsNullOrWhiteSpace(options.DisplayName) || !Path.IsPathFullyQualified(options.AuthorizationDirectory))
            return null;

        try
        {
            using var source = File.OpenRead(Path.Combine(options.AuthorizationDirectory, "approval.json"));
            if (source.Length > 4096) return null;
            var approval = JsonSerializer.Deserialize<Approval>(source);
            if (approval is null || approval.OperationId == Guid.Empty || approval.ExpiresAt.Offset != TimeSpan.Zero ||
                approval.ExpiresAt <= now || approval.ExpiresAt > now.AddMinutes(QaProvisioningOptions.InvitationLifetimeMinutes) ||
                approval.TargetEmail != options.NormalizedTargetEmail ||
                approval.Origin != new Uri(options.PublicBaseUrl.Trim()).GetLeftPart(UriPartial.Authority) ||
                Exists(options, approval.OperationId, "revoked")) return null;
            return approval;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool IsUnspent(QaProvisioningOptions options, Guid id)
    {
        try { return !Exists(options, id, "spent"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool IsReady(QaProvisioningOptions options, Approval approval)
    {
        try
        {
            if (!Exists(options, approval.OperationId, "spent")) return false;
            using var stream = File.OpenRead(MarkerPath(options, approval.OperationId, "ready"));
            if (stream.Length != 32) return false;
            Span<byte> actual = stackalloc byte[32];
            stream.ReadExactly(actual);
            return CryptographicOperations.FixedTimeEquals(actual, Fingerprint(approval));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool Mark(QaProvisioningOptions options, Guid id, string phase, Approval? approval = null)
    {
        try
        {
            using var marker = new FileStream(MarkerPath(options, id, phase), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            if (approval is not null) marker.Write(Fingerprint(approval));
            else marker.WriteByte(1);
            marker.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Exists(QaProvisioningOptions options, Guid id, string phase)
    {
        try { _ = File.GetAttributes(MarkerPath(options, id, phase)); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static byte[] Fingerprint(Approval approval) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(approval));

    private static string MarkerPath(QaProvisioningOptions options, Guid id, string phase) =>
        Path.Combine(options.AuthorizationDirectory, $"{id:N}.{phase}");
}
