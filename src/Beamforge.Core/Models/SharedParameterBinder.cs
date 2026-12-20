using System.Text;

namespace Beamforge.Core.Models;

public sealed record SharedParameterDef(
    string Guid,
    string Name,
    string DataType,
    string DataCategory,
    string GroupId,
    string GroupName,
    bool Visible,
    string Description,
    bool UserModifiable);

public sealed record SharedParameterCatalog(
    string SourceFileName,
    Dictionary<string, string> Groups,
    List<SharedParameterDef> Parameters,
    List<string> BoundCategories,
    List<string> Warnings);

public sealed record ParameterGapItem(
    string ElementCategory,
    string InputParameterName,
    string Reason);

/// <summary>
/// Read-only parser for Autodesk Revit Shared Parameter (.txt) files (*META / *GROUP / *PARAM).
/// Never overwrites the user's shared parameter file; flags missing parameters for user selector
/// instead of silently inventing defaults.
/// </summary>
public static class SharedParameterBinder
{
    public static readonly IReadOnlyList<string> DefaultStructuralCategories =
    [
        "Columns", "Structural Columns", "Structural Framing", "Structural Foundations",
        "Floors", "Roofs", "Walls", "Doors", "Windows", "Grids", "Levels"
    ];

    public static SharedParameterCatalog ParseFileReadOnly(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Shared parameter file not found.", filePath);
        return ParseContent(File.ReadAllText(filePath), Path.GetFileName(filePath));
    }

    public static SharedParameterCatalog ParseContent(string content, string sourceFileName = "shared-parameters.txt")
    {
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parameters = new List<SharedParameterDef>();
        var warnings = new List<string>();
        var section = "";

        foreach (var rawLine in (content ?? "").Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;
            if (line.StartsWith('*'))
            {
                var header = line.Split('\t')[0].Trim().ToUpperInvariant();
                section = header;
                continue;
            }

            var cols = line.Split('\t');
            if (section == "GROUP" || section == "*GROUP")
            {
                if (cols.Length >= 3 && cols[0].Equals("GROUP", StringComparison.OrdinalIgnoreCase))
                    groups[cols[1].Trim()] = cols[2].Trim();
                else if (cols.Length >= 2 && !cols[0].Equals("ID", StringComparison.OrdinalIgnoreCase))
                    groups[cols[0].Trim()] = cols[1].Trim();
            }
            else if (section == "PARAM" || section == "*PARAM")
            {
                if (cols.Length < 6)
                {
                    warnings.Add($"Skipped malformed PARAM line ({cols.Length} columns): {cols[0]}");
                    continue;
                }
                if (cols[0].Equals("PARAM", StringComparison.OrdinalIgnoreCase))
                {
                    var guid = cols[1].Trim();
                    var name = cols[2].Trim();
                    var dataType = cols[3].Trim();
                    var dataCat = cols[4].Trim();
                    var groupId = cols[5].Trim();
                    bool visible = cols.Length <= 6 || cols[6].Trim() != "0";
                    var desc = cols.Length > 7 ? cols[7].Trim() : "";
                    bool userMod = cols.Length <= 8 || cols[8].Trim() != "0";
                    groups.TryGetValue(groupId, out var gName);
                    parameters.Add(new SharedParameterDef(
                        guid, name, dataType, dataCat, groupId, gName ?? groupId, visible, desc, userMod));
                }
            }
        }

        // Enforce mandatory identity parameters presence warning (ElementId is native, BF_ID & Type Mark expected)
        if (!parameters.Any(p => p.Name.Equals("BF_ID", StringComparison.OrdinalIgnoreCase)))
            warnings.Add("Missing 'BF_ID' parameter definition in shared parameter file — Beamforge identity binding required.");

        return new SharedParameterCatalog(
            sourceFileName, groups, parameters, DefaultStructuralCategories.ToList(), warnings);
    }

    /// <summary>
    /// Compares required input study parameter names against the loaded shared parameter file
    /// and reports every missing item explicitly (never silently invents values).
    /// </summary>
    public static List<ParameterGapItem> FindMissingBindings(
        SharedParameterCatalog catalog,
        IReadOnlyList<(string Category, string ParameterName)> required)
    {
        var defined = catalog.Parameters.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gaps = new List<ParameterGapItem>();
        foreach (var (cat, name) in required ?? [])
        {
            if (!defined.Contains(name))
                gaps.Add(new ParameterGapItem(cat, name, $"Parameter '{name}' not found in '{catalog.SourceFileName}' — prompt user selector before building."));
        }
        return gaps;
    }

    public static string MapDadaOpeningCode(string rawCode)
    {
        var c = (rawCode ?? "").Trim().ToUpperInvariant();
        // Locked Beamforge code rule: W1/W2 = walls; WIN1/WIN2/WIN3 = windows!
        return c switch
        {
            "W1" => "WIN1",
            "W2" => "WIN2",
            "W3" => "WIN3",
            _ => c
        };
    }
}
