namespace M2DPlus.Core;

/// <summary>Built-in drawing tolerance and advisory scale bands. Explicit overrides are never clamped.</summary>
public static class TolerancePolicy
{
    public const double DefaultMillimetres = .1;
    public static double Default(double documentTolerance, DocumentUnits units) =>
        DefaultForUnitScale(documentTolerance, Settings.MetresPerUnit(units));

    /// <summary>The built-in floor in document units when the host supplies metres per unit.</summary>
    public static double DefaultForUnitScale(double documentTolerance, double metresPerDocumentUnit)
    {
        if (!double.IsFinite(metresPerDocumentUnit) || metresPerDocumentUnit <= 0)
            throw new ArgumentOutOfRangeException(nameof(metresPerDocumentUnit));
        return Math.Max(documentTolerance, DefaultMillimetres * (.001 / metresPerDocumentUnit));
    }


    public const double DetailScaleMaximum = 5, CoarseScaleMinimum = 50;
    // Intermediate scales use the more demanding band until the next threshold.
    public static double RecommendedMillimetres(double scale) => scale <= DetailScaleMaximum ? .01 : scale < CoarseScaleMinimum ? .1 : 1;

    public static string? ScaleWarning(double tolerance, double scale, DocumentUnits units)
    {
        var mm = tolerance * Settings.MetresPerUnit(units) * 1000;
        var recommended = RecommendedMillimetres(scale);
        return mm > recommended * (1 + 1e-12)
            ? FormattableString.Invariant($"Tolerance {mm:G6} mm is too coarse for scale 1:{scale:G6}; use <= {recommended:G6} mm to resolve drawing detail. Document tolerance is unchanged; tolerance = may override it. See Info for tolerance counts.")
            : null;
    }
}
