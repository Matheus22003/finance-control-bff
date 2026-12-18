using System.Security.Cryptography;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FinanceControl.Bff.Email;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Tests;

public sealed class QaDispatchReconciliationTests
{
    [Fact]
    public async Task ExplicitSmtpRejectionClosesOnlyTheQaAdmission()
    {
        using var f = new Fixture();
        using var controller = f.Open();
        f.Spend();
        var sender = (IQaInvitationSender)new ControlledEmailSender(new RejectingSmtp(), controller);
        await Assert.ThrowsAsync<QaSubmissionRejectedException>(() => sender.SendInvitationAsync(f.Operation, f.DirectoryPath,
            "qa@example.com", "QA", "test", "synthetic", default));
        Assert.Equal(0, controller.GetStatus().Unresolved);
        Assert.True(File.Exists(Path.Combine(f.DirectoryPath, $"{f.Operation:N}.revoked")));
        Assert.False(File.Exists(Path.Combine(f.DirectoryPath, $"{f.Operation:N}.ready")));
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.DirectoryPath, $"qa2-{f.Operation:N}.rejection.json")));
        Assert.Equal("rejected", receipt.RootElement.GetProperty("Outcome").GetString());
        controller.Dispose();
        f.Pause();
        Assert.True(f.Run());
        Assert.True(f.Run());
    }

    private sealed class RejectingSmtp : IApplicationEmailSender, IQaEmailTransport
    {
        public string Transport => "smtp";
        public Task SendAsync(string address, string name, string subject, string html, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
        public Task SendQaAsync(string correlation, string address, string name, string subject, string html, CancellationToken cancellationToken) =>
            throw new QaSubmissionRejectedException("smtp", "MessageNotAccepted", 550);
    }

    [Fact]
    public async Task RejectionReceiptSurvivesFailedRevocationAndInterruptedJournalWrite()
    {
        using var f = new Fixture();
        f.Spend();
        var revoked = Path.Combine(f.DirectoryPath, $"{f.Operation:N}.revoked");
        Directory.CreateDirectory(revoked); // the marker cannot be written
        using (var controller = f.Open())
        {
            var sender = (IQaInvitationSender)new ControlledEmailSender(new RejectingSmtp(), controller);
            await Assert.ThrowsAsync<IOException>(() => sender.SendInvitationAsync(f.Operation, f.DirectoryPath,
                "qa@example.com", "QA", "test", "synthetic", default));
            Assert.Equal(1, controller.GetStatus().Unresolved);
            Assert.Null(controller.TryBegin("delivery"));
        }
        var receiptPath = Path.Combine(f.DirectoryPath, $"qa2-{f.Operation:N}.rejection.json");
        var receipt = File.ReadAllBytes(receiptPath);
        var before = File.ReadAllBytes(f.Journal);
        f.Pause();
        Assert.False(f.Run());
        Assert.Equal(before, File.ReadAllBytes(f.Journal));

        Directory.Delete(revoked);
        f.Revoke();
        f.Save(f.Proof(Guid.NewGuid(), "smtp"));
        Assert.False(f.Run()); // a competing acceptance cannot override the receipt
        Assert.Equal(before, File.ReadAllBytes(f.Journal));
        File.Delete(Path.Combine(f.DirectoryPath, $"{f.Operation:N}.acceptance.json"));
        Assert.True(f.Run());
        var after = File.ReadAllBytes(f.Journal);
        Assert.Equal(before.Length, after.Length);
        using (var journal = File.OpenWrite(f.Journal))
        {
            journal.Write(before);
            journal.Position = 0;
            journal.Write(after.AsSpan(0, 32));
        }
        Assert.True(f.Run());
        Assert.True(f.Run());
        Assert.Equal(after, File.ReadAllBytes(f.Journal));
        Assert.Equal(receipt, File.ReadAllBytes(receiptPath));
        Assert.False(File.Exists(Path.Combine(f.DirectoryPath, $"{f.Operation:N}.ready")));
        using var reopened = f.Open();
        Assert.Equal(0, reopened.GetStatus().Unresolved);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(550, true)]
    [InlineData(451, false)]
    [InlineData(250, false)]
    public async Task SmtpClassifiesOnlyPermanentSubmissionRejection(int finalStatus, bool rejected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        async Task<string?> ObserveAsync()
        {
            using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 loopback ESMTP");
            string? messageId = null;
            var data = false;
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (data)
                {
                    if (line.StartsWith("Message-Id:", StringComparison.OrdinalIgnoreCase)) messageId = line[11..].Trim();
                    if (line == ".")
                    {
                        if (finalStatus == 0) return messageId;
                        await writer.WriteLineAsync($"{finalStatus} Synthetic response");
                        if (finalStatus != 250) return messageId;
                        data = false;
                    }
                }
                else if (line == "QUIT") return messageId; // acceptance observed, disconnect response lost
                else if (line == "DATA")
                {
                    data = true;
                    await writer.WriteLineAsync("354 End with dot");
                }
                else await writer.WriteLineAsync("250 OK");
            }
            return null;
        }

        var observation = ObserveAsync();
        IQaEmailTransport smtp = new SmtpEmailSender(Options.Create(new EmailOptions
        { Host = "127.0.0.1", Port = port, FromAddress = "sender@example.com", FromName = "Synthetic" }));
        var id = $"fcqa2-{Guid.NewGuid():N}";
        var error = await Record.ExceptionAsync(() => smtp.SendQaAsync(id, "recipient@example.com",
            "Synthetic", "test", "test", timeout.Token));
        Assert.Equal(rejected, error is QaSubmissionRejectedException);
        Assert.Equal($"<{id}@finance-control.invalid>", await observation);
    }

    [Theory]
    [InlineData("smtp")]
    [InlineData("brevo")]
    public async Task LostReply_CanOnlyRecoverItsOwnAcceptance(string transport)
    {
        using var f = new Fixture();
        var provider = new LostReply(transport);
        using (var controller = f.Open())
        {
            var sender = (IQaInvitationSender)new ControlledEmailSender(provider, controller);
            await Assert.ThrowsAsync<IOException>(() => sender.SendInvitationAsync(f.Operation, f.DirectoryPath,
                "qa@example.com", "QA", "test", "synthetic", default));
            Assert.Equal(1, controller.GetStatus().Unresolved);
        }
        var before = File.ReadAllBytes(f.Journal);
        var admission = Guid.ParseExact(provider.Correlation![6..], "N");
        var proof = f.Proof(admission, transport);
        f.Pause();
        Assert.False(f.Run());
        f.Save(proof);
        Assert.False(f.Run()); // no revocation
        f.Revoke();
        f.Save(proof with { EvidenceSha256 = new string('b', 64) });
        Assert.False(f.Run()); // tampered
        f.Save(f.Proof(Guid.NewGuid(), transport));
        Assert.False(f.Run()); // genuine signature, another admission
        f.Save(f.Proof(admission, transport == "smtp" ? "brevo" : "smtp"));
        Assert.False(f.Run());
        f.Save(proof);
        using (var locked = f.Open()) Assert.False(f.Run());
        Assert.Equal(before, File.ReadAllBytes(f.Journal));
        Assert.True(f.Run());
        var after = File.ReadAllBytes(f.Journal);
        Assert.Equal(before.Length, after.Length);
        Assert.True(f.Run());
        f.Save(f.Proof(admission, transport, 'b'));
        Assert.False(f.Run()); // conflicting positive proof

        // Simulate an interruption after the durable receipt but during the in-place write.
        f.Save(proof);
        using (var journal = File.OpenWrite(f.Journal))
        {
            journal.Write(before);
            journal.Position = 0;
            journal.Write(after.AsSpan(0, 16));
        }
        Assert.True(f.Run());
        Assert.Equal(after, File.ReadAllBytes(f.Journal));
        using var reopened = f.Open();
        Assert.Equal(0, reopened.GetStatus().Unresolved);
        Assert.Equal("Paused", reopened.GetStatus().State);
        Assert.Equal(1, provider.Acceptances);
    }

    [Theory]
    [InlineData("delivery")]
    [InlineData("outbox")]
    public void OrdinaryAndOutboxEntriesCannotBeReconciled(string kind)
    {
        using var f = new Fixture();
        using (var controller = f.Open())
        {
            using var entry = controller.TryBegin(kind)!;
            if (kind == "outbox") entry.SetOutboxReference(f.Operation);
            f.Save(f.Proof(Guid.ParseExact(entry.QaCorrelation[6..], "N"), "smtp"));
        }
        var original = File.ReadAllBytes(f.Journal);
        f.Pause();
        f.Revoke();
        Assert.False(f.Run());
        Assert.Equal(original, File.ReadAllBytes(f.Journal));
    }

    private sealed class LostReply(string transport) : IApplicationEmailSender, IQaEmailTransport
    {
        public string Transport => transport;
        public string? Correlation { get; private set; }
        public int Acceptances { get; private set; }
        public Task SendAsync(string address, string name, string subject, string html, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
        public Task SendQaAsync(string correlation, string address, string name, string subject, string html,
            CancellationToken cancellationToken)
        {
            Correlation = correlation;
            Acceptances++;
            throw new IOException("Synthetic lost response.");
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("qa-reconcile-").FullName;
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly Guid _generation = Guid.NewGuid();
        public Guid Operation { get; } = Guid.NewGuid();
        public string DirectoryPath => _root;
        public string Journal => Path.Combine(_root, "dispatch-journal.json");
        private EmailDispatchOptions OptionsValue => new() { JournalPath = _root, ControlPath = Path.Combine(_root, "control.json") };
        public Fixture() => Signal("Running", _generation);
        private void Signal(string state, Guid generation) => File.WriteAllText(OptionsValue.ControlPath,
            JsonSerializer.Serialize(new { state, generation }));
        public void Pause() => Signal("Paused", Guid.NewGuid());
        public void Revoke()
        {
            Spend();
            File.WriteAllText(Path.Combine(_root, $"{Operation:N}.revoked"), "1");
        }
        public void Spend() => File.WriteAllText(Path.Combine(_root, $"{Operation:N}.spent"), "1");
        public EmailDispatchController Open() => new(Options.Create(OptionsValue));
        public bool Run() => QaDispatchReconciliation.Run(OptionsValue, _root,
            Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo()), Operation);
        public QaAcceptanceProof Proof(Guid admission, string transport, char evidence = 'a')
        {
            var proof = new QaAcceptanceProof(Operation, admission, _generation, transport,
                $"fcqa2-{admission:N}", "accepted", new string(evidence, 64), "");
            return proof with { Signature = Convert.ToBase64String(_key.SignData(proof.Statement(),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) };
        }
        public void Save(QaAcceptanceProof proof) => File.WriteAllText(
            Path.Combine(_root, $"{Operation:N}.acceptance.json"), JsonSerializer.Serialize(proof));
        public void Dispose() { _key.Dispose(); Directory.Delete(_root, true); }
    }
}
