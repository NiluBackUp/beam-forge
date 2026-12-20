using System.Text.Json.Serialization;
using Beamforge.Core.Models;

namespace Beamforge.Core.Revit;

/// <summary>
/// Strict whitelisted action patch for Revit Visibility/Graphics, DisplayStyle, Pin/Unpin,
/// live family/type swaps, and per-room floor slab offset/boundary edits.
/// Never generates or executes arbitrary Python code — every action requires explicit confirmation.
/// </summary>
public sealed class VisibilityActionPatch
{
    public string PatchId { get; set; } = "vgp_" + Guid.NewGuid().ToString("N")[..10];
    public string Prompt { get; set; } = "";
    public string Scope { get; set; } = "active_view"; // "active_view" | "3d_view"
    public bool RequiresConfirmation { get; set; } = true;
    public bool Destructive { get; set; }
    public string Summary { get; set; } = "";
    public List<VisibilityActionItem> Actions { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public string ParserSource { get; set; } = "deterministic"; // "deterministic" | "gemini-schema"
}

public sealed class VisibilityActionItem
{
    /// <summary>
    /// Allowed values: hide | unhide | isolate | reset_vg | set_display_style |
    /// pin | unpin | swap_type | set_slab_offset | update_slab_boundary | remove_detail_lines
    /// </summary>
    public string Action { get; set; } = "";
    public string Scope { get; set; } = "active_view";
    public List<string> Categories { get; set; } = [];
    public List<string> TargetBfIds { get; set; } = [];
    public string? DisplayStyle { get; set; }
    public string? TargetFamilyName { get; set; }
    public string? TargetTypeName { get; set; }
    public string? RoomKeyword { get; set; }
    public double? ElevationOffsetIn { get; set; }
    public List<Point2D>? BoundaryFt { get; set; }
    public string Description { get; set; } = "";
}

public sealed class LiveRevitFamilyTypeInfo
{
    public string Category { get; set; } = "";
    public string FamilyName { get; set; } = "";
    public string TypeName { get; set; } = "";
    public long? TypeId { get; set; }
    public bool IsActive { get; set; }
}

public sealed class LiveRevitElementInfo
{
    public string BfId { get; set; } = "";
    public string? RevitUniqueId { get; set; }
    public long? RevitElementId { get; set; }
    public string Category { get; set; } = "";
    public string FamilyName { get; set; } = "";
    public string TypeName { get; set; } = "";
    public bool Pinned { get; set; }
    public bool HiddenInActiveView { get; set; }
    public double? LevelElevationFt { get; set; }
    public double? ElevationOffsetIn { get; set; }
    public string? RoomName { get; set; }
    public List<Point2D>? BoundaryFt { get; set; }
}

public sealed class RoomSlabUpdateRequest
{
    public string? RoomName { get; set; }
    public double? ElevationOffsetIn { get; set; }
    public double? ThicknessIn { get; set; }
    public List<Point2D>? BoundaryFt { get; set; }
    public string? TargetFamilyName { get; set; }
    public string? TargetTypeName { get; set; }
    public bool Confirmed { get; set; }
}

public sealed class RoomSlabUpdateResult
{
    public bool Ok { get; set; }
    public string ElementId { get; set; } = "";
    public string Summary { get; set; } = "";
    public double? PreviousOffsetIn { get; set; }
    public double? NewOffsetIn { get; set; }
    public List<Point2D> PreviousBoundaryFt { get; set; } = [];
    public List<Point2D> NewBoundaryFt { get; set; } = [];
    public bool RequiresConfirmation { get; set; }
    public bool AppliedToRevit { get; set; }
    public string? Error { get; set; }
}

public sealed class BridgeVgApplyResponse
{
    public bool Ok { get; set; }
    public string? ActiveViewName { get; set; }
    public string? DisplayStyle { get; set; }
    public int AffectedCount { get; set; }
    public List<string> AppliedActions { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class BridgeLiveFamiliesResponse
{
    public bool Ok { get; set; }
    public string? ActiveDocumentTitle { get; set; }
    public List<LiveRevitFamilyTypeInfo> Families { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class BridgeLiveModelSyncResponse
{
    public bool Ok { get; set; }
    public string? ActiveDocumentTitle { get; set; }
    public string? ActiveViewName { get; set; }
    public string? DisplayStyle { get; set; }
    public List<LiveRevitElementInfo> Elements { get; set; } = [];
    public string? Error { get; set; }
}

public static class VisibilityAllowList
{
    public static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "hide", "unhide", "isolate", "reset_vg", "set_display_style",
        "pin", "unpin", "swap_type", "set_slab_offset", "update_slab_boundary", "remove_detail_lines"
    };

    public static readonly HashSet<string> AllowedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "beams", "columns", "foundations", "walls", "slabs",
        "doors", "windows", "stairs", "grids", "levels", "detail_lines"
    };

    public static readonly HashSet<string> AllowedDisplayStyles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Wireframe", "HiddenLine", "Shading", "ShadingWithEdges", "ConsistentColors", "Realistic"
    };

    public static bool ValidatePatch(VisibilityActionPatch patch, out List<string> errors)
    {
        errors = [];
        if (patch.Actions.Count == 0)
            errors.Add("Patch contains zero actions.");
        foreach (var a in patch.Actions)
        {
            if (!AllowedActions.Contains(a.Action))
                errors.Add($"Unsupported action '{a.Action}'.");
            foreach (var c in a.Categories)
            {
                if (!AllowedCategories.Contains(c))
                    errors.Add($"Unsupported category '{c}'.");
            }
            if (a.Action.Equals("set_display_style", StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(a.DisplayStyle) || !AllowedDisplayStyles.Contains(a.DisplayStyle)))
            {
                errors.Add($"Unsupported display style '{a.DisplayStyle}'.");
            }
            if (a.Action.Equals("update_slab_boundary", StringComparison.OrdinalIgnoreCase) &&
                (a.BoundaryFt is null || a.BoundaryFt.Count < 3))
            {
                errors.Add("update_slab_boundary requires at least 3 boundary vertices.");
            }
        }
        return errors.Count == 0;
    }
}
