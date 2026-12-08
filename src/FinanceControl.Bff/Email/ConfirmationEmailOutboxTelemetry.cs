using System.Diagnostics.Metrics;

namespace FinanceControl.Bff.Email;

internal static class ConfirmationEmailOutboxTelemetry
{
    private static readonly Meter Meter = new("FinanceControl.Bff.Email");
    private static readonly Counter<long> EnqueuedCounter =
        Meter.CreateCounter<long>("finance_control.auth.confirmation_email.enqueued");
    private static readonly Counter<long> DeliveredCounter =
        Meter.CreateCounter<long>("finance_control.auth.confirmation_email.delivered");
    private static readonly Counter<long> RetriedCounter =
        Meter.CreateCounter<long>("finance_control.auth.confirmation_email.retried");
    private static readonly Counter<long> FailedCounter =
        Meter.CreateCounter<long>("finance_control.auth.confirmation_email.failed");
    private static readonly Histogram<double> ProcessingDuration =
        Meter.CreateHistogram<double>("finance_control.auth.confirmation_email.processing.duration", "ms");

    public static void Enqueued() => EnqueuedCounter.Add(1);

    public static void Delivered(TimeSpan duration)
    {
        DeliveredCounter.Add(1);
        ProcessingDuration.Record(duration.TotalMilliseconds,
            new KeyValuePair<string, object?>("outcome", "delivered"));
    }

    public static void Retried(string failureCode, TimeSpan duration)
    {
        RetriedCounter.Add(1, new KeyValuePair<string, object?>("failure_code", failureCode));
        ProcessingDuration.Record(duration.TotalMilliseconds,
            new KeyValuePair<string, object?>("outcome", "retry"));
    }

    public static void Failed(string failureCode, TimeSpan duration)
    {
        FailedCounter.Add(1, new KeyValuePair<string, object?>("failure_code", failureCode));
        ProcessingDuration.Record(duration.TotalMilliseconds,
            new KeyValuePair<string, object?>("outcome", "failed"));
    }
}
