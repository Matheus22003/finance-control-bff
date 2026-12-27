using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FinanceControl.Bff.Auth;

public static class EmailAddressPolicy
{
    private const string LocalPartCharacters =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!#$%&'*+/=?^_`{|}~-";

    public const string AllowedIdentityUserNameCharacters = LocalPartCharacters + "@.";

    private static readonly HashSet<string> ReservedTopLevelDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "arpa",
        "example",
        "internal",
        "invalid",
        "local",
        "localhost",
        "onion",
        "test"
    };

    // P6-3: the same syntax rules as the registration policy, optionally without the reserved top-level domain
    // refusal, so the friend-request validator can reuse it instead of drifting from what the product emits.
    public static bool IsValid(string? email, bool allowReservedTopLevelDomains = false)
    {
        if (string.IsNullOrEmpty(email) || email.Length > 254 || email.Any(char.IsWhiteSpace)) return false;

        var separator = email.IndexOf('@');
        if (separator <= 0 || separator != email.LastIndexOf('@')) return false;

        var localPart = email[..separator];
        if (localPart.Length > 64 || localPart[0] == '.' || localPart[^1] == '.' ||
            localPart.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var character in localPart)
        {
            if (character != '.' && !LocalPartCharacters.Contains(character)) return false;
        }

        var domain = email[(separator + 1)..];
        if (domain.Length > 253) return false;

        var labels = domain.Split('.');
        if (labels.Length < 2) return false;

        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || !IsAsciiLetterOrDigit(label[0]) ||
                !IsAsciiLetterOrDigit(label[^1]) ||
                (label.StartsWith("xn--", StringComparison.OrdinalIgnoreCase) &&
                 !IsValidPunycodeLabel(label)))
            {
                return false;
            }

            foreach (var character in label)
            {
                if (!IsAsciiLetterOrDigit(character) && character != '-') return false;
            }
        }

        var topLevelDomain = labels[^1];
        return IsValidTopLevelDomain(topLevelDomain) &&
            (allowReservedTopLevelDomains || !ReservedTopLevelDomains.Contains(topLevelDomain));
    }

    private static bool IsValidTopLevelDomain(string label) =>
        label.Length >= 2 &&
        (label.All(IsAsciiLetter) ||
         IsValidPunycodeLabel(label));

    private static bool IsValidPunycodeLabel(string label)
    {
        try
        {
            return !string.Equals(
                new IdnMapping().GetUnicode(label),
                label,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsAsciiLetterOrDigit(char character) =>
        IsAsciiLetter(character) || character is >= '0' and <= '9';

    private static bool IsAsciiLetter(char character) =>
        character is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
}
