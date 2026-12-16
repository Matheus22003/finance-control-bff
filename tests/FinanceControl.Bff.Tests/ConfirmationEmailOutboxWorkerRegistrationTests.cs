using FinanceControl.Bff.Email;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace FinanceControl.Bff.Tests;

public sealed class ConfirmationEmailOutboxWorkerRegistrationTests
{
    [Fact]
    public void ProductionWorkerCanBeExplicitlyPausedBeforeHostedServiceRegistration()
    {
        var environment = new TestHostEnvironment("Production");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailOutboxWorker:Enabled"] = "false"
            })
            .Build();

        Assert.False(ConfirmationEmailOutboxWorkerRegistration.IsEnabled(environment, configuration));
    }

    [Fact]
    public void ProductionWorkerRemainsEnabledWhenExplicitlyConfigured()
    {
        var environment = new TestHostEnvironment("Production");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailOutboxWorker:Enabled"] = "true"
            })
            .Build();

        Assert.True(ConfirmationEmailOutboxWorkerRegistration.IsEnabled(environment, configuration));
    }

    [Fact]
    public void TestingEnvironmentAlwaysSkipsTheHostedWorker()
    {
        var environment = new TestHostEnvironment("Testing");
        var configuration = new ConfigurationBuilder().Build();

        Assert.False(ConfirmationEmailOutboxWorkerRegistration.IsEnabled(environment, configuration));
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "FinanceControl.Bff.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
