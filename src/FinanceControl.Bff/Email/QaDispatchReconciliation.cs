using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Email;

internal sealed record QaAcceptanceProof(Guid Operation, Guid Admission, Guid Generation,
    string Transport, string Correlation, string Outcome, string EvidenceSha256, string Signature)
{
    internal byte[] Statement() => Encoding.ASCII.GetBytes(
        $"FC-QA2-ACCEPTANCE-V1\n{Operation:N}\n{Admission:N}\n{Generation:D}\n{Transport}\n{Correlation}\n{Outcome}\n{EvidenceSha256}\n");

    internal bool Verify(Guid operation, string publicKey)
    {
        if (Operation != operation || Operation == Guid.Empty || Admission == Guid.Empty || Generation == Guid.Empty ||
            Transport is not ("smtp" or "brevo") || Correlation != $"fcqa2-{Admission:N}" || Outcome != "accepted" ||
            EvidenceSha256 is not { Length: 64 } || !EvidenceSha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            !EvidenceSha256.Any(c => c != '0') || Signature is not { Length: 88 } || publicKey.Length is < 1 or > 512)
            return false;
        using var key = ECDsa.Create();
        var der = Convert.FromBase64String(publicKey);
        key.ImportSubjectPublicKeyInfo(der, out var read);
        return read == der.Length && key.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7" &&
            key.VerifyData(Statement(), Convert.FromBase64String(Signature), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}

internal static class QaDispatchReconciliation
{
    internal static bool Run(EmailDispatchOptions dispatch, string authorizationDirectory, string publicKey, Guid operation)
    {
        try
        {
            if (operation == Guid.Empty || !Path.IsPathFullyQualified(authorizationDirectory) ||
                !File.Exists(Path.Combine(authorizationDirectory, $"{operation:N}.spent")) ||
                !File.Exists(Path.Combine(authorizationDirectory, $"{operation:N}.revoked"))) return false;
            using var controller = new EmailDispatchController(Options.Create(dispatch), reconcileOnly: true);
            if (File.Exists(Path.Combine(dispatch.JournalPath, $"qa2-{operation:N}.rejection.json")))
                return controller.ResumeQaRejection(operation, authorizationDirectory);
            using var input = File.OpenRead(Path.Combine(authorizationDirectory, $"{operation:N}.acceptance.json"));
            if (input.Length is <= 0 or > 4096) return false;
            var proof = JsonSerializer.Deserialize<QaAcceptanceProof>(input);
            if (proof is null || !proof.Verify(operation, publicKey)) return false;
            return controller.ReconcileQa(proof);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                        JsonException or FormatException or CryptographicException)
        {
            return false;
        }
    }
}

public sealed partial class EmailDispatchController
{
    private sealed record RejectionReceipt(Guid Operation, Guid Admission, string Generation, string Transport,
        string Correlation, string Outcome, string Phase, int Status);

    private static bool IsRejection(RejectionReceipt receipt) => receipt.Operation != Guid.Empty &&
        receipt.Admission != Guid.Empty && Guid.TryParseExact(receipt.Generation, "D", out _) &&
        receipt.Correlation == $"fcqa2-{receipt.Admission:N}" && receipt.Outcome == "rejected" &&
        (receipt.Transport == "smtp" && receipt.Status is >= 500 and <= 599 &&
            receipt.Phase is "SenderNotAccepted" or "RecipientNotAccepted" or "MessageNotAccepted" ||
         receipt.Transport == "brevo" && receipt.Status == 400 && receipt.Phase == "request-validation");

    private string RejectionPath(Guid operation) => Path.Combine(_options.JournalPath, $"qa2-{operation:N}.rejection.json");

    private bool RecordQaRejection(Guid admission, string authorizationDirectory, QaSubmissionRejectedException rejection)
    {
        lock (_sync)
        {
            if (_fault is not null || !_active.Contains(admission) || !_entries.TryGetValue(admission, out var entry) ||
                entry.Kind != "delivery" || entry.Reference is not Guid operation || entry.QaTransport != rejection.Transport ||
                !Path.IsPathFullyQualified(authorizationDirectory)) return false;
            var receipt = new RejectionReceipt(operation, admission, entry.Generation, rejection.Transport,
                $"fcqa2-{admission:N}", "rejected", rejection.Phase, rejection.Status);
            if (!IsRejection(receipt) || File.Exists(Path.Combine(_options.JournalPath, $"qa2-{operation:N}.receipt.json"))) return false;
            try
            {
                var path = RejectionPath(operation);
                var staging = path + $".{Guid.NewGuid():N}.tmp";
                using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, receipt);
                    file.Flush(flushToDisk: true);
                }
                File.Move(staging, path);
                SyncDirectory(_options.JournalPath);
                var revoked = Path.Combine(authorizationDirectory, $"{operation:N}.revoked");
                if (!File.Exists(revoked))
                {
                    using var marker = new FileStream(revoked, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    marker.WriteByte(1);
                    marker.Flush(flushToDisk: true);
                }
                return CloseQaRejection(receipt, authorizationDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    internal bool ResumeQaRejection(Guid operation, string authorizationDirectory)
    {
        lock (_sync)
        {
            if (_journal is null || _active.Count != 0 || ReadSignal().State != "Paused" ||
                File.Exists(Path.Combine(_options.JournalPath, $"qa2-{operation:N}.receipt.json")) ||
                File.Exists(Path.Combine(authorizationDirectory, $"{operation:N}.acceptance.json"))) return false;
            using var input = File.OpenRead(RejectionPath(operation));
            if (input.Length is <= 0 or > 4096) return false;
            var receipt = JsonSerializer.Deserialize<RejectionReceipt>(input);
            return receipt is not null && receipt.Operation == operation && IsRejection(receipt) &&
                CloseQaRejection(receipt, authorizationDirectory);
        }
    }

    private bool CloseQaRejection(RejectionReceipt receipt, string authorizationDirectory)
    {
        if (_journal is null || !File.Exists(Path.Combine(authorizationDirectory, $"{receipt.Operation:N}.spent")) ||
            !File.Exists(Path.Combine(authorizationDirectory, $"{receipt.Operation:N}.revoked")) ||
            File.Exists(Path.Combine(authorizationDirectory, $"{receipt.Operation:N}.ready"))) return false;
        var before = JsonSerializer.SerializeToUtf8Bytes(new JournalData(1,
            [new(receipt.Admission, "delivery", receipt.Generation, receipt.Operation, receipt.Transport)]));
        var empty = JsonSerializer.SerializeToUtf8Bytes(new JournalData(1, []));
        var after = new byte[before.Length];
        Array.Fill(after, (byte)' ');
        empty.CopyTo(after, 0);
        if (_journal.Length != before.Length && _journal.Length != empty.Length) return false;
        _journal.Position = 0;
        var current = new byte[(int)_journal.Length];
        _journal.ReadExactly(current);
        if (current.AsSpan().SequenceEqual(after) || current.AsSpan().SequenceEqual(empty)) return _active.Count == 0;
        if (current.Length != before.Length) return false;
        if (_active.Count != 0 && !current.AsSpan().SequenceEqual(before)) return false;
        for (var i = 0; i < current.Length; i++)
            if (current[i] != before[i] && current[i] != after[i]) return false;
        SyncDirectory(authorizationDirectory);
        SyncDirectory(_options.JournalPath);
        try
        {
            _journal.Position = 0;
            _journal.Write(after);
            _journal.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _fault = "journal_write_failed";
            return false;
        }
        _entries.Remove(receipt.Admission);
        return true;
    }

    internal bool ReconcileQa(QaAcceptanceProof proof)
    {
        lock (_sync)
        {
            if (_journal is null || _active.Count != 0 || ReadSignal().State != "Paused") return false;
            var receiptPath = Path.Combine(_options.JournalPath, $"qa2-{proof.Operation:N}.receipt.json");
            // Intentionally require the sole canonical pending entry. Neither ordinary deliveries
            // nor outbox entries, mixed journals or records lacking the QA marker qualify.
            var before = JsonSerializer.SerializeToUtf8Bytes(new JournalData(1,
                [new(proof.Admission, "delivery", proof.Generation.ToString("D"), proof.Operation, proof.Transport)]));
            var empty = JsonSerializer.SerializeToUtf8Bytes(new JournalData(1, []));
            var after = new byte[before.Length];
            Array.Fill(after, (byte)' ');
            empty.CopyTo(after, 0);
            if (_journal.Length != before.Length && _journal.Length != empty.Length) return false;
            _journal.Position = 0;
            var current = new byte[(int)_journal.Length];
            _journal.ReadExactly(current);

            if (File.Exists(receiptPath))
            {
                using var receipt = File.OpenRead(receiptPath);
                if (receipt.Length is <= 0 or > 4096 || JsonSerializer.Deserialize<QaAcceptanceProof>(receipt) != proof)
                    return false;
                if (current.AsSpan().SequenceEqual(after) || current.AsSpan().SequenceEqual(empty)) return true;
                if (current.Length != before.Length) return false;
                for (var i = 0; i < current.Length; i++)
                    if (current[i] != before[i] && current[i] != after[i]) return false;
            }
            else
            {
                if (_fault is not null || !current.AsSpan().SequenceEqual(before)) return false;
                var staging = receiptPath + $".{Guid.NewGuid():N}.tmp";
                using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, proof);
                    file.Flush(flushToDisk: true);
                }
                File.Move(staging, receiptPath);
            }

            // Durable receipt first, same locked inode second. The older reader sees valid
            // version-1 JSON plus whitespace; no replacement, truncation or new journal.
            SyncDirectory(_options.JournalPath);
            _journal.Position = 0;
            _journal.Write(after);
            _journal.Flush(flushToDisk: true);
            _entries.Remove(proof.Admission);
            return true;
        }
    }
}
