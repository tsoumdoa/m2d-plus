using System.Text.Json;

namespace M2DPlus.Rhino.Tests;

/// <summary>Private owner models are named in git only by label. The local, uncommitted
/// <c>owner/manifest.json</c> under <c>M2D_MODELS</c> maps each label to its file.</summary>
internal static class OwnerModels
{
    internal static string Root => Environment.GetEnvironmentVariable("M2D_MODELS") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "m2d-plus-models");

    /// <summary>The model's path, or a path that does not exist when the manifest or label is absent,
    /// so callers that skip on a missing file keep skipping.</summary>
    internal static string Resolve(string label)
    {
        var folder = Path.Combine(Root, "owner");
        var missing = Path.Combine(folder, label + ".missing.3dm");
        var manifest = Path.Combine(folder, "manifest.json");
        if (!File.Exists(manifest)) return missing;
        using var json = JsonDocument.Parse(File.ReadAllBytes(manifest));
        return json.RootElement.TryGetProperty("models", out var models) && models.TryGetProperty(label, out var model) &&
            model.TryGetProperty("file", out var file) && file.GetString() is { Length: > 0 } name
            ? Path.Combine(folder, name) : missing;
    }
}
