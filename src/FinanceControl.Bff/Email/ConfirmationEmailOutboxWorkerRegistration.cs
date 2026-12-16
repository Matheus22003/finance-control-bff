using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace FinanceControl.Bff.Email;

public static class ConfirmationEmailOutboxWorkerRegistration
{
    public static bool IsEnabled(IHostEnvironment environment, IConfiguration configuration) =>
        !environment.IsEnvironment("Testing") &&
        configuration.GetValue("EmailOutboxWorker:Enabled", true);
}
