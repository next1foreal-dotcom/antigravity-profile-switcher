namespace AntigravitySwitcher.Core.Services;

/// <summary>
/// How much the page is zoomed for a given WebView size (DIP). The UI is laid out for a ~660x690 window;
/// larger windows magnify the whole page (type, spacing, radii, title bar) by the tighter of the two axis
/// ratios, so a maximized window shows the same composition bigger instead of a small island in a dark field.
/// Never below 1 (small windows keep their layout) and capped so 4K stays readable rather than poster-sized.
/// The page reports how tall its content is at zoom 1 (more accounts = taller); the height ratio uses that
/// instead of the design height when larger, so a maximized window zooms only as far as every row still fits.
/// </summary>
public static class UiScale
{
    public const double BaseWidth = 660;
    public const double BaseHeight = 690;
    public const double Max = 1.8;

    public static double For(double widthDip, double heightDip, double contentHeight = BaseHeight)
    {
        if (!(widthDip > 0) || !(heightDip > 0)) return 1.0;
        var tall = double.IsFinite(contentHeight) && contentHeight > BaseHeight ? contentHeight : BaseHeight;
        var fit = Math.Min(widthDip / BaseWidth, heightDip / tall);
        return Math.Clamp(fit, 1.0, Max);
    }
}
