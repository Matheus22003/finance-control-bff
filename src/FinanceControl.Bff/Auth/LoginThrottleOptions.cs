using System.ComponentModel.DataAnnotations;

namespace FinanceControl.Bff.Auth;

/// <summary>
/// Progressive delay after failed sign-ins, counted per account and never per address: behind the edge the
/// address is the zrok hop and changes per request, so an address-keyed limit does not slow a password guesser.
/// The key is the normalized e-mail, so the delay is the same whether or not the account exists.
/// </summary>
public sealed class LoginThrottleOptions
{
    public const string SectionName = "LoginThrottle";

    // Failures that are free within the window before the delay starts: a person mistyping a password is not
    // punished, a guesser pays from the eleventh try on.
    [Range(0, 100)]
    public int FreeAttempts { get; init; } = 10;

    // Seconds added per failure beyond FreeAttempts, capped so an account can never be locked out for good.
    [Range(0, 3_600)]
    public int SecondsPerFailure { get; init; } = 2;

    [Range(0, 86_400)]
    public int MaxDelaySeconds { get; init; } = 60;

    // Failures older than this are forgotten, so a legitimate owner recovers after the window without help.
    [Range(1, 1_440)]
    public int WindowMinutes { get; init; } = 15;

    // Ceiling on tracked accounts: once it is reached the expired records go first and then the oldest, so a
    // flood of distinct addresses cannot grow memory without bound.
    [Range(100, 1_000_000)]
    public int MaxEntries { get; init; } = 20_000;
}
