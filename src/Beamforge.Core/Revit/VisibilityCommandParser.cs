using System.Text.RegularExpressions;

namespace Beamforge.Core.Revit;

/// <summary>
/// Deterministic free-text prompt parser that converts user Visibility/Graphics,
/// DisplayStyle, Pin/Unpin, Type Swap, and Room Slab instructions into a strict,
/// whitelisted, confirmation-gated JSON patch. Zero arbitrary code execution.
/// </summary>
public static partial class VisibilityCommandParser
{
    [GeneratedRegex(@"\b([A-Z0-9]+-[A-Z0-9\-]+)\b", RegexOptions.Compiled)]
    private static partial Regex BfIdRegex();

    [GeneratedRegex(@"(?:(-?\d+(?:\.\d+)?)\s*(?:in|inch|inches|"")(?:\s*(below|above|down|up))?)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OffsetInchesRegex();

    [GeneratedRegex(@"(?:replace|swap|change|assign)\b.*?\b(?:with|to|as)\s+([A-Za-z0-9_\-\s\(\)\.\/xX]+?)(?:\s+in\s+(?:the\s+)?(?:3d|view|active|model)|\s*$|\s*[.,;])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SwapTargetRegex();

    public static VisibilityActionPatch ParsePrompt(
        string prompt,
        IEnumerable<string>? selectedBfIds = null,
        string? defaultScope = null)
    {
        var raw = (prompt ?? "").Trim();
        var lower = raw.ToLowerInvariant();
        var selected = (selectedBfIds ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var scope = defaultScope is "active_view" or "3d_view"
            ? defaultScope
            : (Regex.IsMatch(lower, @"\b(3d|3-d|3d space|3d model|3d view)\b") ? "3d_view" : "active_view");

        var patch = new VisibilityActionPatch
        {
            Prompt = raw,
            Scope = scope,
            RequiresConfirmation = true,
            ParserSource = "deterministic"
        };

        // Guard against arbitrary code injection / unsupported scripting instructions
        if (Regex.IsMatch(lower, @"\b(import\s+os|subprocess|eval\(|exec\(|system\.io\.file\.delete|rm\s+-rf|powershell)\b"))
        {
            patch.Warnings.Add("Arbitrary code or shell commands are blocked. Only whitelisted Revit VG/Sync actions are allowed.");
            patch.Summary = "Blocked unsafe instruction — zero actions generated.";
            return patch;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            patch.Warnings.Add("Enter a prompt such as 'hide and isolate beams and columns in 3D' or 'show view in shaded'.");
            patch.Summary = "Empty prompt.";
            return patch;
        }

        var mentionedIds = BfIdRegex().Matches(raw)
            .Select(m => m.Groups[1].Value)
            .Where(id => id.Any(char.IsDigit)) // avoid plain hyphenated words
            .Concat(selected)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var cats = ExtractCategories(lower);

        // 1. Reset visibility / graphics
        if (Regex.IsMatch(lower, @"\b(reset|clear|restore|show all)\b.*\b(visibility|vg|view|hidden|isolate|elements|all)\b") ||
            lower.Trim() is "reset" or "reset vg" or "reset visibility" or "unhide all" or "show all")
        {
            patch.Actions.Add(new VisibilityActionItem
            {
                Action = "reset_vg",
                Scope = scope,
                Description = $"Reset temporary hide/isolate and unhide Beamforge categories in {(scope == "3d_view" ? "3D view" : "active view")}."
            });
        }

        // 2. Display style
        var style = ExtractDisplayStyle(lower);
        if (style is not null)
        {
            patch.Actions.Add(new VisibilityActionItem
            {
                Action = "set_display_style",
                Scope = scope,
                DisplayStyle = style,
                Description = $"Set {(scope == "3d_view" ? "3D view" : "active view")} Display Style to {style}."
            });
        }

        // 3. Remove detail lines (destructive -> explicit flag!)
        if (Regex.IsMatch(lower, @"\b(remove|delete|clear)\b.*\bdetail\s*lines?\b"))
        {
            patch.Destructive = true;
            patch.Actions.Add(new VisibilityActionItem
            {
                Action = "remove_detail_lines",
                Scope = "active_view",
                Categories = ["detail_lines"],
                Description = "Delete Beamforge-tagged reference/detail lines (confirmed destructive action)."
            });
        }

        // 4. Pin / Unpin elements (e.g. grids, levels, foundations, or selected IDs)
        bool wantsUnpin = Regex.IsMatch(lower, @"\bunpin\b");
        bool wantsPin = !wantsUnpin && Regex.IsMatch(lower, @"\bpin\b");
        if (wantsPin || wantsUnpin)
        {
            var pinCats = cats.Count > 0 ? cats : (mentionedIds.Count == 0 ? ["grids", "levels"] : []);
            patch.Actions.Add(new VisibilityActionItem
            {
                Action = wantsUnpin ? "unpin" : "pin",
                Scope = scope,
                Categories = pinCats,
                TargetBfIds = mentionedIds,
                Description = $"{(wantsUnpin ? "Unpin" : "Pin")} {DescribeTargets(pinCats, mentionedIds)}."
            });
        }

        // 5. Hide / Unhide / Isolate (supports combined "hide and isolate all beams and columns in 3D"!)
        bool wantsUnhide = Regex.IsMatch(lower, @"\bunhide\b");
        bool wantsIsolate = Regex.IsMatch(lower, @"\bisolate\b");
        bool wantsHide = !wantsUnhide && Regex.IsMatch(lower, @"\bhide\b");

        if (wantsUnhide && (cats.Count > 0 || mentionedIds.Count > 0))
        {
            patch.Actions.Add(new VisibilityActionItem
            {
                Action = "unhide",
                Scope = scope,
                Categories = cats,
                TargetBfIds = mentionedIds,
                Description = $"Unhide {DescribeTargets(cats, mentionedIds)} in {(scope == "3d_view" ? "3D view" : "active view")}."
            });
        }
        else
        {
            if (wantsIsolate && (cats.Count > 0 || mentionedIds.Count > 0))
            {
                patch.Actions.Add(new VisibilityActionItem
                {
                    Action = "isolate",
                    Scope = scope,
                    Categories = cats,
                    TargetBfIds = mentionedIds,
                    Description = $"Isolate {DescribeTargets(cats, mentionedIds)} in {(scope == "3d_view" ? "3D view" : "active view")} (hides all other elements in that view)."
                });
            }
            else if (wantsHide && (cats.Count > 0 || mentionedIds.Count > 0))
            {
                patch.Actions.Add(new VisibilityActionItem
                {
                    Action = "hide",
                    Scope = scope,
                    Categories = cats,
                    TargetBfIds = mentionedIds,
                    Description = $"Hide {DescribeTargets(cats, mentionedIds)} in {(scope == "3d_view" ? "3D view" : "active view")}."
                });
            }
            else if (wantsHide || wantsIsolate)
            {
                patch.Warnings.Add("Specify which element category (beams, columns, foundations, walls, slabs, doors, windows, stairs, grids, levels) or select BF_ID(s) to hide/isolate.");
            }
        }

        // 6. Per-room slab offset (e.g. "attached bath slab 5 inches below bedroom slab")
        bool mentionsSlab = cats.Contains("slabs") || lower.Contains("slab") || lower.Contains("floor");
        var mOff = OffsetInchesRegex().Match(lower);
        var roomKw = ExtractRoomKeyword(lower);
        if (mentionsSlab && mOff.Success && double.TryParse(mOff.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var valIn))
        {
            var dir = mOff.Groups[2].Value.ToLowerInvariant();
            double signedIn = valIn;
            if ((dir is "below" or "down" || lower.Contains("below") || lower.Contains("lower") || lower.Contains("drop") || lower.Contains("sunken")) && signedIn > 0)
                signedIn = -signedIn;
            patch.Actions.Add(new VisibilityActionItem
            {
                Action = "set_slab_offset",
                Scope = "active_view",
                Categories = ["slabs"],
                TargetBfIds = mentionedIds,
                RoomKeyword = roomKw,
                ElevationOffsetIn = signedIn,
                Description = $"Set {(roomKw is not null ? $"'{roomKw}' " : "")}floor slab elevation offset to {signedIn:0.##} in (creates/updates per-room slab in Revit & Beamforge)."
            });
        }

        // 7. Family / Type swap (e.g. "replace concrete beam with timber beam" or "swap foundation F1-01 to F1-72x72")
        if (Regex.IsMatch(lower, @"\b(replace|swap|change|assign)\b") &&
            !patch.Actions.Any(a => a.Action is "set_display_style" or "set_slab_offset"))
        {
            var mSwap = SwapTargetRegex().Match(raw);
            if (mSwap.Success)
            {
                var target = mSwap.Groups[1].Value.Trim();
                if (target.Length >= 2 && (cats.Count > 0 || mentionedIds.Count > 0))
                {
                    patch.Destructive = true;
                    patch.Actions.Add(new VisibilityActionItem
                    {
                        Action = "swap_type",
                        Scope = scope,
                        Categories = cats,
                        TargetBfIds = mentionedIds,
                        TargetTypeName = target,
                        Description = $"Swap {DescribeTargets(cats, mentionedIds)} to loaded Revit type matching '{target}' (resolved strictly from active document families)."
                    });
                }
            }
        }

        if (patch.Actions.Count == 0 && patch.Warnings.Count == 0)
        {
            patch.Warnings.Add("No whitelisted VG/Sync action matched. Try: 'hide and isolate beams and columns in 3D', 'show view in shaded', 'pin grids and levels', 'set bath slab 5 inches below bedroom', or 'replace beam with <loaded type>'.");
        }

        patch.Summary = patch.Actions.Count > 0
            ? $"{patch.Actions.Count} action(s) prepared for {(scope == "3d_view" ? "3D view" : "active view")} — confirm before applying to Revit."
            : "No actionable commands generated.";

        return patch;
    }

    private static List<string> ExtractCategories(string lower)
    {
        var found = new List<string>();
        void AddIf(string cat, string pattern)
        {
            if (Regex.IsMatch(lower, pattern)) found.Add(cat);
        }
        AddIf("beams", @"\b(beams?|framing|girders?)\b");
        AddIf("columns", @"\b(columns?|cols?|piers?)\b");
        AddIf("foundations", @"\b(foundations?|footings?|pile caps?|pads?)\b");
        AddIf("walls", @"\b(walls?)\b");
        AddIf("slabs", @"\b(slabs?|floors?)\b");
        AddIf("doors", @"\b(doors?)\b");
        AddIf("windows", @"\b(windows?|glazing)\b");
        AddIf("stairs", @"\b(stairs?|staircases?)\b");
        AddIf("grids", @"\b(grids?|gridlines?)\b");
        AddIf("levels", @"\b(levels?|datums?)\b");
        return found;
    }

    private static string? ExtractDisplayStyle(string lower)
    {
        if (Regex.IsMatch(lower, @"\bconsistent\s*colors?\b")) return "ConsistentColors";
        if (Regex.IsMatch(lower, @"\bshaded\s*with\s*edges\b|\bshading\s*with\s*edges\b")) return "ShadingWithEdges";
        if (Regex.IsMatch(lower, @"\bhidden\s*lines?\b|\bhidden\s*colors?\b|\bhlr\b")) return "HiddenLine";
        if (Regex.IsMatch(lower, @"\bwire\s*frame\b")) return "Wireframe";
        if (Regex.IsMatch(lower, @"\brealistic\b")) return "Realistic";
        if (Regex.IsMatch(lower, @"\bshaded?\b|\bshading\b")) return "Shading";
        return null;
    }

    private static string? ExtractRoomKeyword(string lower)
    {
        foreach (var kw in new[] { "attached bath", "master bath", "master bedroom", "bathroom", "toilet", "bath", "wc", "washroom", "bedroom", "kitchen", "living", "dining", "laundry", "hall", "balcony", "terrace", "deck" })
        {
            if (lower.Contains(kw)) return kw;
        }
        return null;
    }

    private static string DescribeTargets(List<string> cats, List<string> ids)
    {
        var parts = new List<string>();
        if (cats.Count > 0) parts.Add(string.Join(", ", cats));
        if (ids.Count > 0) parts.Add($"IDs [{string.Join(", ", ids.Take(6))}{(ids.Count > 6 ? $" +{ids.Count - 6} more" : "")}]");
        return parts.Count > 0 ? string.Join(" + ", parts) : "selected elements";
    }
}
