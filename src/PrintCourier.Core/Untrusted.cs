using System.Globalization;
using System.Text;

namespace PrintCourier;

/// <summary>Texts and files from the other side of a connection (a web page or a server) before they are used.</summary>
public static class Untrusted
{
    private static readonly byte[] ExitLanguage = "\e%-12345X"u8.ToArray();

    /// <summary>
    /// One line without control and invisible characters (they could rewrite a terminal or turn the text around) and not longer
    /// than <paramref name="max"/>.
    /// </summary>
    public static string Line(string text, int max)
    {
        var line = new StringBuilder(Math.Min(text.Length, max));
        foreach (var c in text)
        {
            if (line.Length == max)
            {
                line.Length = char.IsLowSurrogate(line[max - 1]) ? max - 2 : max - 1;
                return line.Append('…').ToString();
            }

            switch (char.GetUnicodeCategory(c))
            {
                case UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator:
                    line.Append(' ');
                    break;
                case not UnicodeCategory.Format:
                    line.Append(c);
                    break;
            }
        }

        return line.ToString();
    }

    /// <summary>
    /// Content of a job. ZPL goes to the printer unchanged, so commands for other kinds of printers (PJL, PostScript) must not get
    /// through: they can change the settings of an office printer or read files stored in it.
    /// </summary>
    public static byte[] File(PrintFormat format, string base64)
    {
        byte[] data;
        try
        {
            data = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new IOException(Lang.T("The file to print is damaged (invalid base64).", "Soubor k tisku je poškozený (neplatný base64)."));
        }

        if (format == PrintFormat.Pdf)
        {
            var start = data.AsSpan(0, Math.Min(data.Length, 1024)).IndexOf("%PDF"u8);
            return start >= 0 && data.AsSpan(0, start).IndexOf(ExitLanguage) < 0
                ? data
                : throw new IOException(Lang.T("The file is not a PDF.", "Soubor není PDF."));
        }

        var text = data.AsSpan().TrimStart(" \t\r\n\0"u8);
        return data.AsSpan().IndexOf(ExitLanguage) < 0 && !text.StartsWith("%!"u8) && !text.StartsWith("@PJL"u8)
            ? data
            : throw new IOException(Lang.T("The file is not ZPL, it has commands for another kind of printer.", "Soubor není ZPL, má příkazy pro jiný druh tiskárny."));
    }
}
