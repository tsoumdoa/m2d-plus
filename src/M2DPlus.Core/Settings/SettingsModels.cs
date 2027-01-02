using System.Collections.Immutable;
using M2DPlus.Core.Sections;

namespace M2DPlus.Core;

public enum DocumentUnits { Millimetres, Centimetres, Metres, Kilometres, Inches, Feet }
/// <summary>Where a setting came from, strongest first: the Depth input (depth only), the Settings input, the view
/// object's <c>m2d.*</c> user text (<see cref="EditorView"/>), the component menu (<see cref="EditorAll"/>), then
/// the built-in default or Auto. The two Editor* names are kept from the removed editor (UX rev. 4 §6).</summary>
public enum SettingSource { Input, EditorView, EditorAll, Default, Auto, DepthInput }
public enum DiagnosticSeverity { Remark, Warning, Error }
public enum FarClipMode { None, Line, NoLine }
public enum CropMode { Auto, Off }
public enum GlassMode { Opaque, Clear }
/// <summary>Interval is written and shown as <see cref="Experimental.IntervalVisibility.IntervalPolicy.Key"/>.</summary>
public enum VisibilityMode { Hld, Pipes, Raster, Interval }
public static class VisibilityModes
{
    /// <summary>Engines that mesh the complete prepared batch, need their own memory reservation and may hand the view to HLD.</summary>
    public static bool UsesMeshes(this VisibilityMode mode) => mode is VisibilityMode.Raster or VisibilityMode.Interval;
}
public enum EngineMode { Exact, Native }
public enum WeightMode { Auto, Layers }
/// <summary>How outputs are split into branches (UX §1.3). Auto is by layer for document mode or an all-referenced
/// Geometry input, else by object; see <see cref="Output.OutputTree.Effective"/>.</summary>
public enum OutputTreeMode { Auto, Layer, Object }
/// <summary>How Bake arranges its layers (owner decision 2026-11-16, UX §8.1). Bake-time only: never re-solves or re-presents.
/// The line type is always the leaf, except in the classic <see cref="ViewType"/> layout kept for existing files.
/// Text: <c>view-layer</c> (default) · <c>layer-view</c> · <c>layer</c> · <c>view-type</c>; see <see cref="Bake.BakeNames.Layer"/>.</summary>
public enum BakeLayout { ViewLayer, LayerView, Layer, ViewType }
public enum ViewSourceKind { Rectangle, Plane, Box, ClippingPlane, NamedView, Vector, Direction }
public enum DistanceMode { Auto, Off, Value }

/// <summary>Distance in document units, or an explicit Auto/Off instruction.</summary>
public sealed record DistanceSetting
{
    public DistanceMode Mode { get; }
    public double Value { get; }
    private DistanceSetting(DistanceMode mode, double value) { Mode = mode; Value = value; }
    public static DistanceSetting Auto { get; } = new(DistanceMode.Auto, 0);
    public static DistanceSetting Off { get; } = new(DistanceMode.Off, 0);
    public static DistanceSetting At(double value) => double.IsFinite(value) && value >= 0
        ? new(DistanceMode.Value, value) : throw new ArgumentOutOfRangeException(nameof(value));
}

public sealed record SettingsDiagnostic(DiagnosticSeverity Severity, string Message,
    int? ViewIndex = null, int? Branch = null, int? Line = null, string? Key = null);

/// <summary>Values resolved by the host before Core is called. Identity stays stable when named views reorder.</summary>
public sealed record ViewSettingsContext(string Identity, string Name, ViewSourceKind Source,
    bool IsCut, double SceneDepth, double DocumentTolerance, double? SourceDepth = null,
    string? AutomaticName = null);

/// <summary>A defensive immutable copy of authored key/value text; missing keys inherit.</summary>
public sealed class SettingsRow
{
    public ImmutableDictionary<string, string> Values { get; }
    public static SettingsRow Empty { get; } = new(Array.Empty<KeyValuePair<string, string>>());
    public SettingsRow(IEnumerable<KeyValuePair<string, string>> values) => Values = values
        .ToImmutableDictionary(p => p.Key.ToLowerInvariant(), p => p.Value, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Values stored outside the Settings input: the component menu row (<see cref="AllViews"/>) and per-view
/// rows keyed by view identity, read from each view object's <c>m2d.*</c> user text.</summary>
public sealed class EditorSettings
{
    public SettingsRow AllViews { get; }
    public ImmutableDictionary<string, SettingsRow> Views { get; }
    public static EditorSettings Empty { get; } = new(SettingsRow.Empty);
    public EditorSettings(SettingsRow allViews, IEnumerable<KeyValuePair<string, SettingsRow>>? views = null)
    {
        AllViews = allViews;
        Views = (views ?? Array.Empty<KeyValuePair<string, SettingsRow>>()).ToImmutableDictionary(StringComparer.Ordinal);
    }
}

/// <summary>Source describes the effective value; AssignedBy preserves input locks even for Input = auto.</summary>
public sealed record SettingEntry(object? Value, object AuthoredValue, string Text,
    SettingSource Source, SettingSource AssignedBy)
{
    public bool IsSetByInput => AssignedBy is SettingSource.Input or SettingSource.DepthInput;
    public string SourceDescription => AssignedBy == SettingSource.DepthInput ? Source == SettingSource.Auto ? "auto (set by Depth input)" : "set by Depth input"
        : IsSetByInput ? Source == SettingSource.Auto ? "auto (set by input)" : "set by input"
        : Source switch { SettingSource.EditorView => "view object", SettingSource.EditorAll => "component menu",
            SettingSource.Default => "default", _ => "auto" };
}

public sealed class EffectiveSettings
{
    public ViewSettingsContext View { get; }
    public ImmutableDictionary<string, SettingEntry> Values { get; }
    internal EffectiveSettings(ViewSettingsContext view, ImmutableDictionary<string, SettingEntry> values)
    { View = view; Values = values; }
    public SettingEntry this[string key] => Values[key];
    public T Get<T>(string key) => (T)Values[key].Value!;
    public double Depth => Get<double>("depth");
    /// <summary>Somebody gave the depth as a length. An automatic one ends behind everything, whatever its number says.</summary>
    public bool DepthIsChosen => Values["depth"].AuthoredValue is DistanceSetting { Mode: DistanceMode.Value };
    public double? Beyond => (double?)Values["beyond"].Value;
    public FarClipMode FarClip => Get<FarClipMode>("farclip");
    public bool CutOnly => Get<bool>("cutonly");
    public bool Fade => Get<bool>("fade");
    public double FadeStart => Get<double>("fade.start");
    public double FadeEnd => Get<double>("fade.end");
    public double FadeLimit => Get<double>("fade.limit");
    public bool Crop => Get<bool>("crop");
    public bool Hidden => Get<bool>("hidden");
    /// <summary>The authored hidden flag; HLD uses this requested value.</summary>
    public bool RequestedHidden => (bool)Values["hidden"].AuthoredValue;
    public VisibilityMode Visibility => Get<VisibilityMode>("visibility");
    public bool Tangents => Get<bool>("tangents");
    public bool Seams => Get<bool>("seams");
    public GlassMode Glass => Get<GlassMode>("glass");
    public double Scale => Get<double>("scale");
    public WeightMode Weights => Get<WeightMode>("weights");
    public HatchMode Hatch => Get<HatchMode>("hatch");
    public CutMode Cuts => Get<CutMode>("cuts");
    public DistanceSetting Gap => Get<DistanceSetting>("gap");
    public string Name => Get<string>("name");
    public OutputTreeMode Tree => Get<OutputTreeMode>("tree");
    /// <summary>The bake layer layout. Read at bake time from the latest resolution (UX §8.1).</summary>
    public BakeLayout Bake => Get<BakeLayout>("bake");
    public double Tolerance => Get<double>("tolerance");
    /// <summary>The <c>min visible</c> threshold in document units; 0 = off (REQUIREMENTS, "small gaps").</summary>
    public double MinVisible => Get<double>("min_visible");
    public string VisibilityKey() => "hld-threaded-v4;" + Visibility switch
    {
        VisibilityMode.Raster => Experimental.RasterVisibility.RasterPolicy.Identity + ";",
        VisibilityMode.Interval => Experimental.IntervalVisibility.IntervalPolicy.Identity + (DepthIsChosen ? ";chosen depth;" : ";"),
        _ => ""
    } + string.Join(";", Settings.VisibilityKeys
        .Where(k => (k != "visibility" || Visibility != VisibilityMode.Hld) && (!CutOnly || k is not ("hidden" or "tangents" or "seams")))
        .Select(k => k + "=" + Settings.FormatEffective(k, Values[k].Value)));
    public string Describe() => string.Join(Environment.NewLine, Settings.ActiveKeys.Select(k =>
        $"{k} = {Settings.FormatEffective(k, Values[k].Value)} ({Values[k].SourceDescription})"));
}

public sealed record SettingsResolution(ImmutableArray<EffectiveSettings> Views, ImmutableArray<SettingsDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}
