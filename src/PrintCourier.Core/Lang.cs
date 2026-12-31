using System.Globalization;

namespace PrintCourier;

/// <summary>Texts for people are written in the code in both languages: Czech for Czech and Slovak systems, English elsewhere.</summary>
public static class Lang
{
    /// <summary>PRINTCOURIER_LANG=cs or en overrides the language of the system.</summary>
    public const string Variable = "PRINTCOURIER_LANG";

    public static bool Czech { get; set; } = Detect(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows());

    public static string T(string english, string czech) => Czech ? czech : english;

    internal static bool Detect(Func<string, string?> variable, bool windows)
    {
        // On Linux the program runs without ICU, so .NET does not know the language; the system says it in variables.
        var language = new[] { variable(Variable) }
            .Concat(windows
                ? [CultureInfo.CurrentUICulture.TwoLetterISOLanguageName]
                : [variable("LC_ALL"), variable("LC_MESSAGES"), variable("LANG")])
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return language is not null
            && (language.StartsWith("cs", StringComparison.OrdinalIgnoreCase) || language.StartsWith("sk", StringComparison.OrdinalIgnoreCase));
    }
}
