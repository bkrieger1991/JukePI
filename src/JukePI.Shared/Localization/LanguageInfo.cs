using System.Globalization;

namespace JukePI.Shared.Localization;

/// <summary>
/// Metadata describing a supported UI language.
/// </summary>
public sealed record LanguageInfo(
    string Code,
    string NativeName,
    string EnglishName,
    string CultureName)
{
    public CultureInfo Culture => CultureInfo.GetCultureInfo(CultureName);
}
