namespace AntigravitySwitcher.Core.Services;

/// <summary>
/// Tray menu colours, taken from the same joyboi tokens as ui.html so the menu follows the page's resolved
/// theme: blackboard in dark, whiteboard in light. Coloured text uses the page's own text-grade recipes
/// (dark --danger = #e5484d 86% + white; light --danger = #e5484d 72% + black; light green text = the
/// avatar-ink recipe, #34c759 62% + black), so every label clears 4.5:1 on the menu and on its hover fill.
/// </summary>
public sealed record TrayPalette(string Shell, string FillHover, string Ink, string Ink2, string Running, string Danger, string SelectedInk)
{
    public static readonly TrayPalette Blackboard = new(
        Shell: "#1A1A1A", FillHover: "#262626", Ink: "#FFFFFF", Ink2: "#B4B4B4",
        Running: "#34C759", Danger: "#E96266", SelectedInk: "#FFFFFF");

    public static readonly TrayPalette Whiteboard = new(
        Shell: "#FFFFFF", FillHover: "#ECEBE7", Ink: "#17181A", Ink2: "#5C5B56",
        Running: "#207B37", Danger: "#A53437", SelectedInk: "#17181A");

    public static TrayPalette For(bool dark) => dark ? Blackboard : Whiteboard;
}
