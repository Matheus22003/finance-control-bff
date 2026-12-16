using System.Net;
using FinanceControl.Bff.Email;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Tests;

public sealed class EmailDispatchControllerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"state\":\"running\",\"generation\":\"ab\"}")]
    [InlineData("{\"state\":\"Running\",\"generation\":\"00000000-0000-0000-0000-000000000000\"}")]
    [InlineData("{\"state\":\"Running\",\"generation\":\"d0599e63-c922-46fa-b782-0396ea3405b5\",\"state\":\"Paused\"}")]
    public void AbsentOrInvalidControlNeverAdmits(string? content)
    {
        using var fixture = new Fixture();
        if (content is null) File.Delete(fixture.ControlPath);
        else File.WriteAllText(fixture.ControlPath, content);
        using var controller = fixture.Create();
        Assert.Null(controller.TryBegin("outbox"));
        Assert.Null(controller.TryBegin("delivery"));
        Assert.Equal("Invalid", controller.GetStatus().RequestedState);
    }

    [Fact]
    public void LivePauseDrainsAndOnlyExplicitRunningReopens()
    {
        using var fixture = new Fixture();
        using var controller = fixture.Create();
        var operation = Assert.IsType<EmailDispatchController.Operation>(controller.TryBegin("outbox"));
        Assert.Equal("Running", controller.GetStatus().State);
        var generation = fixture.Signal("Paused");
        Assert.Equal("Pausing", controller.GetStatus().State);
        Assert.Equal(1, controller.GetStatus().InFlight);
        Assert.Null(controller.TryBegin("outbox"));
        Assert.Null(controller.TryBegin("delivery"));
        operation.Complete();
        operation.Dispose();
        Assert.Equal("Paused", controller.GetStatus().State);
        Assert.Equal(generation, controller.GetStatus().Generation);
        Assert.Equal(0, controller.GetStatus().Unresolved);
        fixture.Signal("Running");
        using var next = Assert.IsType<EmailDispatchController.Operation>(controller.TryBegin("delivery"));
        next.Complete();
    }

    [Fact]
    public void PausedSurvivesControllerRestartAndNewInstance()
    {
        using var fixture = new Fixture();
        var generation = fixture.Signal("Paused");
        string instance;
        using (var controller = fixture.Create())
        {
            Assert.Equal("Paused", controller.GetStatus().State);
            instance = controller.GetStatus().InstanceId;
        }
        using var restarted = fixture.Create();
        Assert.Equal("Paused", restarted.GetStatus().State);
        Assert.Equal(generation, restarted.GetStatus().Generation);
        Assert.NotEqual(instance, restarted.GetStatus().InstanceId);
        Assert.Null(restarted.TryBegin("delivery"));
    }

    [Fact]
    public void InterruptedOperationSurvivesRestartAndCannotBeClearedByRunning()
    {
        using var fixture = new Fixture();
        using (var controller = fixture.Create())
        {
            using var operation = Assert.IsType<EmailDispatchController.Operation>(controller.TryBegin("outbox"));
            operation.SetOutboxReference(Guid.NewGuid());
            // No Complete: simulate failure or process interruption.
        }
        fixture.Signal("Running");
        using var restarted = fixture.Create();
        Assert.Equal("Pausing", restarted.GetStatus().State);
        Assert.Equal(1, restarted.GetStatus().Unresolved);
        Assert.Equal(0, restarted.GetStatus().InFlight);
        Assert.Null(restarted.TryBegin("outbox"));
        Assert.Null(restarted.TryBegin("delivery"));
    }

    [Fact]
    public void DuplicateReplicaCannotOwnTheSameJournal()
    {
        using var fixture = new Fixture();
        using var first = fixture.Create();
        using var second = fixture.Create();
        Assert.NotNull(second.GetStatus().Fault);
        Assert.Null(second.TryBegin("delivery"));
        using var admitted = Assert.IsType<EmailDispatchController.Operation>(first.TryBegin("delivery"));
        admitted.Complete();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("{\"Version\":2,\"Entries\":[]}")]
    public void CorruptJournalFailsClosed(string content)
    {
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.DirectoryPath, "dispatch-journal.json"), content);
        using var controller = fixture.Create();
        Assert.NotNull(controller.GetStatus().Fault);
        Assert.NotEqual("Paused", controller.GetStatus().State);
        Assert.Null(controller.TryBegin("outbox"));
    }

    [Fact]
    public void MissingJournalDirectoryDoesNotSilentlyCreateAnEphemeralOne()
    {
        using var fixture = new Fixture();
        using var controller = new EmailDispatchController(Options.Create(new EmailDispatchOptions
        {
            ControlPath = fixture.ControlPath,
            JournalPath = Path.Combine(fixture.DirectoryPath, "missing")
        }));
        Assert.NotNull(controller.GetStatus().Fault);
        Assert.Null(controller.TryBegin("delivery"));
    }

    [Fact]
    public async Task DirectSendDrainsWithoutAcceptingANewDelivery()
    {
        using var fixture = new Fixture();
        using var controller = fixture.Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new ControlledEmailSender(new DelegateSender(async token =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
        }), controller);
        var sending = Send(sender);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Signal("Paused");
        Assert.Equal("Pausing", controller.GetStatus().State);
        await Assert.ThrowsAsync<EmailDispatchPausedException>(() => Send(sender));
        release.SetResult();
        await sending;
        Assert.Equal("Paused", controller.GetStatus().State);
        Assert.Equal(0, controller.GetStatus().Unresolved);
    }

    [Fact]
    public async Task TransportUncertaintyBlocksAllFurtherClaimsAndSends()
    {
        using var fixture = new Fixture();
        using var controller = fixture.Create();
        var calls = 0;
        var sender = new ControlledEmailSender(new DelegateSender(_ =>
        {
            calls++;
            throw new HttpRequestException("Synthetic lost response after possible acceptance.");
        }), controller);
        await Assert.ThrowsAsync<EmailDeliveryUncertainException>(() => Send(sender));
        fixture.Signal("Paused");
        Assert.Equal("Pausing", controller.GetStatus().State);
        Assert.Equal(1, controller.GetStatus().Unresolved);
        fixture.Signal("Running");
        Assert.Null(controller.TryBegin("outbox"));
        await Assert.ThrowsAsync<EmailDispatchPausedException>(() => Send(sender));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(401, false)]
    [InlineData(429, false)]
    [InlineData(408, true)]
    [InlineData(500, true)]
    public async Task OnlyDefiniteProviderRejectionsPermitRetry(int status, bool uncertain)
    {
        using var fixture = new Fixture();
        using var controller = fixture.Create();
        var sender = new ControlledEmailSender(new DelegateSender(_ =>
            throw EmailDeliveryException.FromHttpResponse((HttpStatusCode)status, null)), controller);
        if (uncertain) await Assert.ThrowsAsync<EmailDeliveryUncertainException>(() => Send(sender));
        else await Assert.ThrowsAsync<EmailDeliveryException>(() => Send(sender));
        Assert.Equal(uncertain ? 1 : 0, controller.GetStatus().Unresolved);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("192.0.2.1", false)]
    [InlineData(null, false)]
    public void StatusAuthorizationUsesRealPeerNotForwardedHeader(string? peer, bool allowed)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = peer is null ? null : IPAddress.Parse(peer);
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        Assert.Equal(allowed, EmailDispatchEndpoints.IsLocalPeer(context));
    }

    private static Task Send(IApplicationEmailSender sender) =>
        sender.SendAsync("synthetic@example.test", "Synthetic", "Fixture", "Fixture", CancellationToken.None);

    private sealed class DelegateSender(Func<CancellationToken, Task> send) : IApplicationEmailSender
    {
        public Task SendAsync(string recipientAddress, string recipientName, string subject,
            string htmlBody, CancellationToken cancellationToken) => send(cancellationToken);
    }

    private sealed class Fixture : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "email-barrier-" + Guid.NewGuid().ToString("N"));
        public string ControlPath => Path.Combine(DirectoryPath, "control.json");
        public Fixture() { Directory.CreateDirectory(DirectoryPath); Signal("Running"); }
        public string Signal(string state)
        {
            var generation = Guid.NewGuid().ToString("D");
            var temporary = ControlPath + ".new";
            File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(new { state, generation }));
            File.Move(temporary, ControlPath, overwrite: true);
            return generation;
        }
        public EmailDispatchController Create() => new(Options.Create(new EmailDispatchOptions
        {
            ControlPath = ControlPath, JournalPath = DirectoryPath
        }));
        public void Dispose()
        {
            foreach (var name in new[] { "control.json", "control.json.new", "dispatch-journal.json" })
                File.Delete(Path.Combine(DirectoryPath, name));
            Directory.Delete(DirectoryPath);
        }
    }
}
