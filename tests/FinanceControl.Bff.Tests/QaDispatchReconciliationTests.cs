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
    public async Task SmtpTransmitsTheOpaqueMessageIdBeforeTheFinalReply()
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
                    if (line == ".") return messageId; // record accepted DATA, deliberately lose reply
                }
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
        await Assert.ThrowsAsync<MailKit.Net.Smtp.SmtpProtocolException>(() => smtp.SendQaAsync(id, "recipient@example.com",
            "Synthetic", "test", "test", timeout.Token));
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
            await Assert.ThrowsAsync<IOException>(() => sender.SendInvitationAsync(f.Operation,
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
        public string Journal => Path.Combine(_root, "dispatch-journal.json");
        private EmailDispatchOptions OptionsValue => new() { JournalPath = _root, ControlPath = Path.Combine(_root, "control.json") };
        public Fixture() => Signal("Running", _generation);
        private void Signal(string state, Guid generation) => File.WriteAllText(OptionsValue.ControlPath,
            JsonSerializer.Serialize(new { state, generation }));
        public void Pause() => Signal("Paused", Guid.NewGuid());
        public void Revoke()
        {
            File.WriteAllText(Path.Combine(_root, $"{Operation:N}.spent"), "1");
            File.WriteAllText(Path.Combine(_root, $"{Operation:N}.revoked"), "1");
        }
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
