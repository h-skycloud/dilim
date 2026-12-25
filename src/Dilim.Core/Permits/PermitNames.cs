using System.Globalization;
using System.Text.RegularExpressions;

namespace Dilim.Core.Permits;

/// <summary>What all files of a permit project have in common.</summary>
/// <param name="Project">Six characters given by the municipality: two of the year, four of a running number.</param>
/// <param name="Building">Two characters; "00" when there is only one building.</param>
/// <param name="Revision">Three digits; "000" until a revision is asked for.</param>
public sealed record PermitProject(string Project, string Building, string Discipline, string Revision);

/// <summary>What the name of one file tells about its sheet. Empty parts aren't known yet.</summary>
/// <param name="Place">The floor, or where a section or elevation is.</param>
public sealed record PermitSheet(string Element, string Kind, string Type, string Place)
{
    public static PermitSheet Unknown { get; } = new("", "", "", "");
}

/// <summary>
/// File names of digital permit projects: nine parts joined with "_", such as
/// 270123_00_MM_XXXX_PL_MMC_K00_01_000 (annex 2 of the regulation, see <see cref="PermitCodes"/>).
/// </summary>
public static partial class PermitNames
{
    /// <summary>What stands in a name for a part that isn't known yet.</summary>
    private const char Open = '?';

    /// <summary>
    /// The names of sheets in their order. Sheets that would have the same name are told apart by their number, which
    /// starts at 01.
    /// </summary>
    public static IReadOnlyList<string> Build(PermitProject project, IReadOnlyList<PermitSheet> sheets)
    {
        var numbers = new Dictionary<PermitSheet, int>();
        return [.. sheets.Select(sheet =>
        {
            var number = numbers[sheet] = numbers.GetValueOrDefault(sheet) + 1;
            // The elements of soil projects have three letters. More than 99 sheets of the same kind have no number.
            return string.Join('_', Part(project.Project, 6), Part(project.Building, 2), Part(project.Discipline, 2),
                Part(sheet.Element, sheet.Element.Length == 3 ? 3 : 4), Part(sheet.Kind, 2), Part(sheet.Type, 3), Part(sheet.Place, 3),
                Part(number > 99 ? "" : number.ToString("00", CultureInfo.InvariantCulture), 2), Part(project.Revision, 3));
        })];
    }

    private static string Part(string value, int length) => value.PadRight(length, Open);

    /// <summary>True when every part of a name is there and has the form the regulation gives it.</summary>
    public static bool IsComplete(string name) => Pattern().IsMatch(name);

    public static bool IsProject(string code) => Regex.IsMatch(code, "^[A-Z0-9]{6}$");

    public static bool IsBuilding(string code) => Regex.IsMatch(code, "^[A-Z0-9]{2}$");

    public static bool IsPlace(string code) => Regex.IsMatch(code, "^[A-Z0-9]{3}$");

    public static bool IsRevision(string code) => Regex.IsMatch(code, "^[0-9]{3}$");

    /// <summary>Text typed for a code: capitals without accents, nothing else than letters and digits.</summary>
    public static string Code(string? text) => string.Concat(PermitTitles.Fold(text ?? "").Where(char.IsAsciiLetterOrDigit));

    /// <summary>Reads a name that already has this form, with or without a file extension.</summary>
    public static bool TryRead(string name, out PermitProject project, out PermitSheet sheet)
    {
        var match = Pattern().Match(name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name);
        var parts = match.Success ? match.Value.Split('_') : ["", "", "", "", "", "", "", "", ""];
        project = new PermitProject(parts[0], parts[1], parts[2], parts[8]);
        sheet = new PermitSheet(parts[3], parts[4], parts[5], parts[6]);
        return match.Success && PermitCodes.Disciplines.Any(d => d.Code == parts[2]);
    }

    [GeneratedRegex("^[A-Z0-9]{6}_[A-Z0-9]{2}_[A-Z]{2}_[A-Z]{3,4}_[A-Z]{2}_[A-Z]{3}_[A-Z0-9]{3}_[0-9]{2}_[0-9]{3}$")]
    private static partial Regex Pattern();
}
