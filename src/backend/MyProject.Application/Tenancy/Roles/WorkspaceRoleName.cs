using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace MyProject.Application.Tenancy.Roles;

/// <summary>Display and lookup rules for workspace role names. Uniqueness applies within one workspace only.</summary>
public static class WorkspaceRoleName
{
    /// <summary>Maximum display length, in UTF-16 code units, after trimming.</summary>
    public const int MaxLength = 64;

    /// <summary>Longest stored lookup name, matching the column.</summary>
    private const int MaxNormalizedLength = 256;

    /// <summary>
    /// Composes and trims a candidate name, then derives the lookup form that decides uniqueness, so names that
    /// differ only by case, compatibility forms or surrounding whitespace collide.
    /// </summary>
    /// <param name="value">Candidate display name.</param>
    /// <param name="display">The trimmed, composed display name.</param>
    /// <param name="normalized">The lookup name stored for uniqueness.</param>
    /// <returns>Whether the name is a usable single line within the limits.</returns>
    public static bool TryNormalize(string? value, [NotNullWhen(true)] out string? display,
        [NotNullWhen(true)] out string? normalized)
    {
        display = null;
        normalized = null;
        if (value is null || !IsWellFormed(value) || !TryCompose(value, out var composed))
        {
            return false;
        }

        var candidate = composed.Trim();
        if (candidate.Length is 0 or > MaxLength
            || candidate.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
        {
            return false;
        }

        var lookup = candidate.Normalize(NormalizationForm.FormKC).ToUpperInvariant().Trim();
        if (lookup.Length is 0 or > MaxNormalizedLength)
        {
            return false;
        }

        display = candidate;
        normalized = lookup;
        return true;
    }

    // A lone surrogate cannot be stored as UTF-8. Normalization does not reject it on every platform.
    private static bool IsWellFormed(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    // Some platforms throw on input they cannot normalize; treat that as unusable.
    private static bool TryCompose(string value, [NotNullWhen(true)] out string? composed)
    {
        try
        {
            composed = value.Normalize(NormalizationForm.FormC);
            return true;
        }
        catch (ArgumentException)
        {
            composed = null;
            return false;
        }
    }
}
