namespace AJour;

/// <summary>Tableau texte dont les colonnes s'adaptent à la largeur du terminal.</summary>
internal static class ConsoleTable
{
    private const int MinimumColumn = 8;

    public static void Write(string[] headers, IEnumerable<string?[]> rows)
    {
        foreach (string line in Format(headers, rows, AvailableWidth())) Console.WriteLine(line);
    }

    internal static IEnumerable<string> Format(string[] headers, IEnumerable<string?[]> rows, int width)
    {
        var data = rows.Select(r => r.Select(c => string.IsNullOrWhiteSpace(c) ? "-" : c.ReplaceLineEndings(" ")).ToArray()).ToList();
        int[] widths = [.. headers.Select((h, i) => data.Select(r => r[i].Length).Append(h.Length).Max())];

        // Trop large : on réduit la colonne la plus large, caractère par caractère.
        while (widths.Sum() + 2 * (widths.Length - 1) > width && widths.Max() > MinimumColumn)
            widths[Array.IndexOf(widths, widths.Max())]--;

        string Line(string[] cells) => string.Join("  ", cells.Select((c, i) => Fit(c, widths[i]))).TrimEnd();
        yield return Line(headers);
        yield return string.Join("  ", widths.Select(w => new string('─', w)));
        foreach (var row in data) yield return Line(row);
    }

    private static string Fit(string text, int width) =>
        text.Length <= width ? text.PadRight(width) : text[..(width - 1)] + "…";

    private static int AvailableWidth()
    {
        if (Console.IsOutputRedirected) return 200;
        try { return Math.Max(80, Console.WindowWidth - 1); }
        catch (IOException) { return 120; }
    }
}
