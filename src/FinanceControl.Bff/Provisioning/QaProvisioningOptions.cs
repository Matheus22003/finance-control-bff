using FinanceControl.Bff.Auth;

namespace FinanceControl.Bff.Provisioning;

public sealed class QaProvisioningOptions
{
    public const string SectionName = "QaProvisioning";
    public const int InvitationLifetimeMinutes = 15;

    public bool Enabled { get; init; }

    public string AuthorizationDirectory { get; init; } = string.Empty;

    public string TargetEmail { get; init; } = string.Empty;

    public string DisplayName { get; init; } = "Conta QA2";

    public string PublicBaseUrl { get; init; } = string.Empty;

    public string NormalizedTargetEmail => TargetEmail.Trim().ToLowerInvariant();

    public bool HasValidTargetEmail => EmailAddressPolicy.IsValid(NormalizedTargetEmail);

    public bool HasValidPublicBaseUrl =>
        Uri.TryCreate(PublicBaseUrl.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment) &&
        uri.AbsolutePath == "/";
}
