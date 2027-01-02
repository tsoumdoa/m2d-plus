using System.Drawing;
using System.Globalization;
using System.Text.Json;
using M2DPlus.Core;
using M2DPlus.Core.Watch;
using M2DPlus.Measurements;
using M2DPlus.Rhino.Services;
using Rhino;
using Rhino.DocObjects;
using Rhino.DocObjects.Tables;
using Rhino.Geometry;
using Rhino.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace M2DPlus.Rhino.Tests;

/// <summary>Whatever changes in the document, the scene the component draws from is what a first reading of the document gives: same
/// revision, boxes, groups and colours, and the same things watched. So are the clipping planes it looks from. The watch has only events here, as
/// in Rhino with a window.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class SceneFreshnessTests(RhinoHost host, ITestOutputHelper output)
{
    [RhinoTheory]
    [InlineData("document", 1)]
    [InlineData("document in a view box", 2)]
    [InlineData("references", 3)]
    [InlineData("layer names", 4)]
    public void AfterAnyChangeTheSceneIsThatOfAFirstReading(string mode, int seed) => host.Run(() =>
    {
        var thrown = new List<string>();
        void Report(string source, Exception error) => thrown.Add(source + ": " + error);
        HostUtils.OnExceptionReport += Report; DocumentWatch.SimulateInteractive = true;
        try
        {
            using var model = new Model(mode, seed);
            model.Look(); model.Compare("at first");
            for (var i = 0; i < 600; i++)
            {
                var made = new List<string>();
                for (var n = model.Random.Next(4) == 0 ? 3 : 1; n > 0; n--) made.Add(model.Change());
                made.AddRange(model.Look());
                model.Compare($"{mode}, change {i}: {string.Join(", ", made)}");
                Assert.Empty(thrown); // Rhino swallows what an event handler throws.
            }
            var tried = $"{mode}: {model.Readings} readings, {model.Interrupted} interrupted by a change, {model.Kept} times the scene was kept, {model.Restored} shapes in other bytes; {model.Made}";
            output.WriteLine(tried); Assert.True(model.Readings > 50 && model.Interrupted > 5 && model.Kept > 5, tried);
        }
        finally { HostUtils.OnExceptionReport -= Report; DocumentWatch.SimulateInteractive = false; }
    });

    /// <summary>A small document with everything a reading looks at, the changes, and the component's side: one watch and one cache all along.</summary>
    private sealed class Model : IDisposable
    {
        private readonly RhinoDoc _doc = RhinoDoc.CreateHeadless(null);
        private readonly SceneCache _cache = new();
        private readonly DocumentWatch _watch;
        private readonly string _mode;
        private readonly Guid[] _picked;
        private readonly List<int> _layers = new();
        private readonly int[] _definitions;
        private readonly Guid[] _planes;
        private readonly Dictionary<Guid, uint> _planesBefore = new();
        private Reading? _reading;
        private (long Scene, long Views, string Seen)? _views;
        private (string What, Action Do)? _last, _undone;
        private readonly SortedDictionary<string, int> _made = new(StringComparer.Ordinal);
        internal Random Random { get; }
        internal int Readings { get; private set; }
        internal int Interrupted { get; private set; }
        internal int Kept { get; private set; }
        internal int Restored { get; private set; }
        internal string Made => string.Join(", ", _made.Select(m => $"{m.Key} {m.Value}"));

        internal Model(string mode, int seed)
        {
            _mode = mode; Random = new(seed);
            int Layer(string name, int parent = -1)
            {
                var layer = new Layer { Name = name, Color = Colour() }; if (parent >= 0) layer.ParentLayerId = _doc.Layers[parent].Id;
                _layers.Add(_doc.Layers.Add(layer)); return _layers[^1];
            }
            var walls = Layer("Walls"); var inner = Layer("Inner", walls); var fine = Layer("Fine", inner); var roof = Layer("Roof"); Layer("Edge", roof); Layer("Other");
            _doc.HatchPatterns.Add(new HatchPattern { Name = "Plain", FillType = HatchPatternFillType.Solid });
            foreach (var clear in new[] { 0, .5 }) _doc.Materials.Add(new Material { Name = "Material " + clear, Transparency = clear });
            _doc.Layers[fine].SetCustomSectionStyle(Style());
            var small = _doc.InstanceDefinitions.Add("Small", "", Point3d.Origin, Parts(3), Kinds(3));
            using var nested = new InstanceReferenceGeometry(_doc.InstanceDefinitions[small].Id, Transform.Translation(1, 2, 0));
            var large = _doc.InstanceDefinitions.Add("Large", "", Point3d.Origin, [nested, .. Parts(2)], Kinds(3));
            _definitions = [small, large];
            for (var i = 0; i < 24; i++) _doc.Objects.Add(Shape(), Kind());
            for (var i = 0; i < 6; i++) _doc.Objects.AddInstanceObject(_definitions[i % 2], Placement(), Kind());
            _picked = _doc.Objects.GetObjectList(All).Select(o => o.Id).Order().Where((_, i) => i % 3 != 0).ToArray();
            _planes = new[] { "Cut 0", "Cut 1" }.Select(name => { var kind = Kind(); kind.Name = name; return _doc.Objects.AddClippingPlane(new Plane(new Point3d(0, 0, 1), Vector3d.ZAxis), 9, 9, [Guid.Empty], kind); }).ToArray();
            Assert.DoesNotContain(Guid.Empty, _planes);
            _watch = new(_doc);
        }

        // ------------------------------------------------------------------ the component's side

        private sealed record Reading(LeaseEntry<PreparedScene>.Lease Scene, SceneCapture Capture, string Key, long Generation) : IDisposable
        { public void Dispose() => Scene.Dispose(); }

        private CaptureInput[]? Inputs() => _mode switch
        {
            "references" => [.. _picked.Where(id => _doc.Objects.FindId(id) is { IsDeleted: false }).Select((id, i) => new CaptureInput(id, [0], "input/" + i + "/" + id) { SourceItem = i }),
                new(new Sphere(new Point3d(3, 3, 3), 1), [1], "input/sphere/local")],
            "layer names" => [new("Walls*", [0], "input/0/local"), new("Edge", [1], "input/1/local") { SourceItem = 1 }],
            _ => null,
        };
        private bool ByName => _mode is "document" or "layer names";
        /// <summary>What the component reads from the clipping planes on its View input, named there or given. Nothing takes their own colour.</summary>
        private string Seen() => string.Join("\n", _planes.Select((id, i) => ViewRequest.Parse(ByName ? "Cut " + i : id, _doc)).Select(v => v.Cut is { SectionerStyle: { } style } cut
            ? (v with { Cut = cut with { SectionerStyle = style.HasStyle ? style with { ObjectColour = 0, ObjectPrintColour = 0 } : null } }).Revision : v.Revision));
        private IReadOnlyList<ViewRequest> Views => _mode == "document in a view box" ? [PerViewReuseTests.Box()] : [];

        private Reading Read(DocumentWatch watch, SceneCache cache, Action<SceneCapture>? between = null)
        {
            var inputs = Inputs(); var key = SceneCapture.InputKey(_doc, inputs, []); var views = Views;
            var scope = new WatchScope(inputs is null ? WatchMode.Document : WatchMode.Referenced, inputs?.Select(i => i.Value).OfType<string>(), ByName ? [] : _planes, ByName);
            using var capture = new SceneCapture(_doc, watch, inputs, cache, scope: scope, scopeViews: views.Count == 0 ? null : _ => views);
            var generation = watch.Generation;
            // One object a slice, so that a change can come between any two; or all at once, which must not make another scene.
            while (!capture.Step(between is null ? TimeSpan.FromHours(1) : TimeSpan.FromTicks(1))) between?.Invoke(capture);
            var scene = capture.Accept();
            if (watch.Generation == generation) return new(scene, capture, key, generation);
            scene.Dispose(); throw new OperationCanceledException();
        }

        /// <summary>Like the component when Rhino is idle: keeps its scene, or reads again until nothing came between.</summary>
        internal List<string> Look()
        {
            var during = new List<string>();
            for (var tries = 0; ; tries++)
            {
                _watch.VerifyHostState();
                if (_reading is { } known && known.Generation == _watch.Generation && known.Key == SceneCapture.InputKey(_doc, Inputs(), [])) { if (tries == 0) Kept++; return during; }
                _reading?.Dispose(); _reading = null;
                var at = tries < 3 && Random.Next(2) == 0 ? Random.Next(20) : -1;
                try { _reading = Read(_watch, _cache, _ => { if (at-- == 0) during.Add("while it reads: " + Change()); }); Readings++; }
                catch (OperationCanceledException) when (during.Count > 0 && tries < 10) { Interrupted++; }
            }
        }

        internal void Compare(string after)
        {
            if (_views is not { } views || views.Scene != _watch.Generation || views.Views != _watch.ViewGeneration) _views = views = (_watch.Generation, _watch.ViewGeneration, Seen());
            Assert.True(Seen() == views.Seen, $"{after}: the clipping planes are not what was read\nlast change that counted: {_watch.LastReason}");
            using var cache = new SceneCache(); using var watch = new DocumentWatch(_doc); using var fresh = Read(watch, cache);
            // An undo gives an object back under its old serial number, sometimes in other bytes: then the shape decides, and the revisions cannot agree.
            static bool Same(SceneLeaf a, SceneLeaf b) { using var one = a.Geometry.Value.Copy(); using var other = b.Geometry.Value.Copy(); return GeometryBase.GeometryEquals(one, other); }
            var restored = fresh.Scene.Value.TransportLeaves.Zip(_reading!.Scene.Value.TransportLeaves).Where(l => l.First.Identity == l.Second.Identity && l.First.Key != l.Second.Key && Same(l.First, l.Second))
                .Select(l => l.First.Identity).ToHashSet();
            var expected = Lines(fresh, restored); var actual = Lines(_reading, restored); Restored += restored.Count;
            var at = Enumerable.Range(0, Math.Max(expected.Count, actual.Count)).FirstOrDefault(i => i >= expected.Count || i >= actual.Count || expected[i] != actual[i], -1);
            Assert.True(at < 0, $"{after}\nfirst reading: {(at < expected.Count && at >= 0 ? expected[at] : "-")}\nthe scene kept: {(at < actual.Count && at >= 0 ? actual[at] : "-")}\nlast change that counted: {_watch.LastReason}");
        }

        private static List<string> Lines(Reading reading, HashSet<string> restored)
        {
            var scene = reading.Scene.Value; var scope = reading.Capture.Scope; var lines = new List<string>();
            static string Box(BoundingBox b) => string.Join(" ", new[] { b.Min.X, b.Min.Y, b.Min.Z, b.Max.X, b.Max.Y, b.Max.Z }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
            void Set<T>(string name, IEnumerable<T> values) => lines.Add(name + ": " + string.Join(", ", values.Select(v => v!.ToString()).Order(StringComparer.Ordinal)));
            for (var i = 0; i < scene.TransportLeaves.Count; i++)
            {
                var leaf = scene.TransportLeaves[i];
                lines.Add($"leaf {leaf.Identity} item {leaf.SourceItem} at {string.Join(",", leaf.Path)} {(restored.Contains(leaf.Identity) ? "restored" : leaf.Key)} chain {string.Join("|", leaf.Chain)}");
                lines.Add("  box " + Box(scene.FrameBounds[i].Bounds) + " loose " + Box(scene.LooseBounds(i)));
                lines.Add("  section " + JsonSerializer.Serialize(leaf.Section));
            }
            lines.Add("bounds " + Box(scene.Bounds) + $" tolerance {scene.Tolerance:R} {scene.AngleTolerance:R} millimetres {scene.MillimetresPerUnit:R}");
            Set("not drawn", scene.Unsupported); Set("converted", scene.Conversions);
            foreach (var (identity, group) in reading.Capture.Groups.OrderBy(g => g.Key, StringComparer.Ordinal)) lines.Add("group " + identity + " " + JsonSerializer.Serialize(group));
            Set("colours", reading.Capture.Colours); lines.Add("left out: " + reading.Capture.DroppedSummary);
            Set("watched objects", scope.Objects); Set("watched parts", scope.Gated); Set("watched layers", scope.UsedLayers); Set("watched layers of parts", scope.GateLayers);
            Set("watched blocks", scope.Definitions); Set("watched materials", scope.Materials); lines.Add("watches hatch patterns: " + scope.UsesHatchPatterns);
            if (restored.Count == 0) lines.Add("revision " + scene.Revision + " visibility " + scene.VisibilityRevision);
            return lines;
        }

        // ------------------------------------------------------------------ changes

        private static ObjectEnumeratorSettings All => new() { NormalObjects = true, LockedObjects = true, HiddenObjects = true };
        private T One<T>(IReadOnlyList<T> of) => of[Random.Next(of.Count)];
        private Color Colour() => Color.FromArgb(Random.Next(256), Random.Next(256), Random.Next(256));
        private double Number(double size) => (Random.NextDouble() * 2 - 1) * size;
        private Transform Placement() => Random.Next(3) switch
        {
            0 => Transform.Translation(Number(12), Number(12), Number(6)) * Transform.Rotation(Number(3), Vector3d.ZAxis, Point3d.Origin),
            1 => Transform.Translation(Number(12), Number(12), Number(6)) * Transform.Mirror(Plane.WorldYZ),
            _ => Transform.Translation(Number(12), Number(12), Number(6)) * Transform.Scale(Plane.WorldXY, 1, 1.5, .5),
        };
        private GeometryBase Shape()
        {
            var box = new BoundingBox(new Point3d(-1, -1, -1), new Point3d(1 + Random.NextDouble(), 1, 1)); var move = Transform.Translation(Number(12), Number(12), Number(6));
            GeometryBase shape = Random.Next(7) switch
            {
                0 => Mesh.CreateFromBox(box, 2, 2, 2), 1 => Mesh.CreateFromSphere(new Sphere(Point3d.Origin, 1), 8, 6),
                2 => new LineCurve(new Point3d(0, 0, 0), new Point3d(1, 2, Random.NextDouble())), 3 => new ArcCurve(new Circle(Plane.WorldXY, 1 + Random.NextDouble())),
                4 => new Cylinder(new Circle(Plane.WorldXY, 1), 2 + Random.NextDouble()).ToBrep(true, true), 5 => new PlaneSurface(Plane.WorldXY, new Interval(0, 2), new Interval(0, 1)),
                _ => Brep.CreateFromBox(box),
            };
            shape.Transform(move); return shape;
        }
        private SectionStyle Style()
        {
            var style = new SectionStyle { HatchIndex = Random.Next(-1, _doc.HatchPatterns.Count), HatchScale = 1 + Random.NextDouble(), HatchPatternColor = Colour(),
                BackgroundFillMode = One([SectionBackgroundFillMode.None, SectionBackgroundFillMode.SolidColor, SectionBackgroundFillMode.Viewport]), BoundaryVisible = Random.Next(2) == 0 };
            if (Random.Next(2) == 0) style.SetBoundaryLinetype(Dashes());
            return style;
        }
        private Linetype Dashes() { var line = new Linetype { Name = "Dashes" }; line.AppendSegment(1 + Random.NextDouble(), true); line.AppendSegment(1, false); return line; }
        private ObjectAttributes Kind()
        {
            // Its own id, because Rhino's would be another one in every run, and objects are read in the order of their ids.
            var id = new byte[16]; Random.NextBytes(id);
            var kind = new ObjectAttributes { ObjectId = new(id), LayerIndex = One(_layers), Name = Random.Next(2) == 0 ? "" : "Name " + Random.Next(5), Visible = true };
            Restyle(kind, Random.Next(3)); return kind;
        }
        private void Restyle(ObjectAttributes kind, int what)
        {
            switch (what)
            {
                case 0:
                    kind.ColorSource = One([ObjectColorSource.ColorFromLayer, ObjectColorSource.ColorFromObject, ObjectColorSource.ColorFromParent]); kind.ObjectColor = Colour();
                    kind.PlotColorSource = One([ObjectPlotColorSource.PlotColorFromLayer, ObjectPlotColorSource.PlotColorFromObject, ObjectPlotColorSource.PlotColorFromParent]); break;
                case 1:
                    kind.SectionAttributesSource = One([ObjectSectionAttributesSource.FromLayer, ObjectSectionAttributesSource.FromObject, ObjectSectionAttributesSource.FromParent]);
                    kind.SetCustomSectionStyle(Style()); break;
                default:
                    kind.MaterialSource = One([ObjectMaterialSource.MaterialFromLayer, ObjectMaterialSource.MaterialFromObject, ObjectMaterialSource.MaterialFromParent]);
                    kind.MaterialIndex = Random.Next(_doc.Materials.Count); break;
            }
        }
        private GeometryBase[] Parts(int count) => Enumerable.Range(0, count).Select(_ => Shape()).ToArray();
        private ObjectAttributes[] Kinds(int count) => Enumerable.Range(0, count).Select(_ => { var kind = Kind(); if (Random.Next(4) == 0) kind.Visible = false; return kind; }).ToArray();

        /// <summary>One random change with its events. Everything random is drawn before the change, so a redo can make the same one again.</summary>
        internal string Change()
        {
            var (what, change) = Next();
            if (what == "undo") { _undone = _last; _last = null; }
            else if (what == "redo") { _last = _undone; _undone = null; }
            else { _last = (what, change); _undone = null; }
            var before = new Picture(_doc); var record = what == "undo" ? 0 : _doc.BeginUndoRecord(what);
            try { change(); } finally { if (record != 0) _doc.EndUndoRecord(record); }
            before.RaiseChanges(_doc); _made[what] = _made.GetValueOrDefault(what) + 1;
            return what;
        }

        private (string What, Action Do) Next()
        {
            if (_last is not null && Random.Next(8) == 0) return ("undo", () => _doc.Undo());
            if (_undone is { } again && Random.Next(2) == 0) return ("redo", again.Do);
            var objects = _doc.Objects.GetObjectList(All).Select(o => o.Id).Order().ToArray(); var id = One(objects); 
            foreach (var p in _planes) if (_doc.Objects.FindId(p) is { } now) _planesBefore[p] = now.RuntimeSerialNumber;
            var plane = One(_planes); var there = _doc.Objects.FindId(plane) is not null; if (there && Random.Next(6) == 0) id = plane;
            var layer = One(_layers); var another = One(_layers);
            var colour = Colour(); var number = Random.NextDouble(); var yes = Random.Next(2) == 0; var shape = Shape(); var placement = Placement(); var kind = Kind(); var style = Style();
            (string, Action) Attributes(string what, Action<ObjectAttributes> change)
            {
                var changed = _doc.Objects.FindId(id).Attributes.Duplicate(); change(changed);
                return (what, () => _doc.Objects.ModifyAttributes(id, changed, true));
            }
            (string, Action) OfLayer(string what, Action<Layer> change) => (what, () => { var changed = _doc.Layers[layer]; change(changed); _doc.Layers.Modify(changed, layer, true); });
            var which = Random.Next(27); if (which == 2 && _planes.Contains(id)) which = 0; // a clipping plane stays one
            switch (which)
            {
                case 26 when there: return ("clipping depth", () => { var changed = (ClippingPlaneObject)_doc.Objects.FindId(plane); changed.ClippingPlaneGeometry.PlaneDepthEnabled = yes; changed.ClippingPlaneGeometry.PlaneDepth = 1 + number; changed.CommitChanges(); });
                case 26: return ("clipping plane back", () => _doc.Objects.Undelete(_planesBefore[plane]));
                case 0 or 1: return ("move", () => _doc.Objects.Transform(id, placement, true));
                case 2: return ("edit", () => _doc.Objects.Replace(id, shape, true));
                case 3: return ("add", () => _doc.Objects.Add(shape, kind));
                case 4: var definition = One(_definitions); return ("add a block", () => _doc.Objects.AddInstanceObject(definition, placement, kind));
                case 5: if (objects.Length < 20) goto case 3; return ("delete", () => _doc.Objects.Delete(id, true));
                case 6: return ("hide", () => _doc.Objects.Hide(id, true));
                case 7: return ("show", () => { foreach (var hidden in objects) if (_doc.Objects.FindId(hidden) is { IsHidden: true }) _doc.Objects.Show(hidden, true); });
                case 8: return ("lock", () => _ = yes ? _doc.Objects.Lock(id, true) : _doc.Objects.Unlock(id, true));
                case 9: return Attributes("other layer", a => a.LayerIndex = layer);
                case 10 or 11:
                    var toggled = _layers.Where(l => !_doc.Layers[l].IsVisible).ToArray() is { Length: > 0 } off && yes ? One(off) : layer;
                    return ("layer on or off", () => _doc.Layers[toggled].IsVisible = !_doc.Layers[toggled].IsVisible);
                case 12: var name = Random.Next(2) == 0 ? "Layer " + Random.Next(9) : One(["Walls", "Glass", "M2D+", "$M2D Views", "Edge"]); return OfLayer("layer renamed", l => l.Name = name);
                case 13: return ("layer under another", () => { if (layer != another && !_doc.Layers[another].IsChildOf(layer)) _doc.Layers[layer].ParentLayerId = yes ? Guid.Empty : _doc.Layers[another].Id; });
                case 14: return OfLayer("layer colour", l => { l.Color = colour; l.PlotWeight = yes ? .5 : number; });
                case 15: var material = Random.Next(_doc.Materials.Count); return OfLayer("layer material", l => l.RenderMaterialIndex = material);
                case 16: return OfLayer("layer section style", l => { if (yes) l.SetCustomSectionStyle(style); else l.RemoveCustomSectionStyle(); });
                case 17: var what = Random.Next(3); return Attributes(what switch { 0 => "colour", 1 => "section style", _ => "material" }, a => Restyle(a, what));
                case 18: return Attributes("name", a => a.Name = yes && _planes.Contains(id) ? "Cut " + Array.IndexOf(_planes, id) : "Name " + number);
                case 19: return Attributes("user text", a => a.SetUserString(yes ? "m2d.class" : "note", a.GetUserString(yes ? "m2d.class" : "note") is null ? "text" : null));
                case 20: var edited = Random.Next(_doc.Materials.Count); return ("edited material", () => { var m = _doc.Materials[edited]; m.Transparency = yes ? 0 : number; _doc.Materials.Modify(m, edited, true); });
                case 21:
                    // Only the small block: the large one holds an instance of it.
                    var parts = Parts(3); var kinds = Kinds(3); return ("edited block", () => _doc.InstanceDefinitions.ModifyGeometry(_definitions[0], parts, kinds));
                case 22: return ("edited hatch pattern", () => { var p = _doc.HatchPatterns[_doc.HatchPatterns.Count - 1]; _doc.HatchPatterns.Rename(p.Index, "Pattern " + number); });
                case 23:
                    var dashes = Dashes();
                    return Attributes("section boundary", a => { var own = a.GetCustomSectionStyle() ?? style; own.SetBoundaryLinetype(dashes); a.SectionAttributesSource = ObjectSectionAttributesSource.FromObject; a.SetCustomSectionStyle(own); });
                case 24: var units = One([UnitSystem.Millimeters, UnitSystem.Meters, UnitSystem.Inches]); return ("other units", () => { _doc.AdjustModelUnitSystem(units, false); _doc.ModelAbsoluteTolerance = .01; });
                default: return ("other tolerance", () => _doc.ModelAbsoluteTolerance = yes ? .001 : .01);
            }
        }
        public void Dispose() { _reading?.Dispose(); _watch.Dispose(); _cache.Dispose(); _doc.Dispose(); }
    }

    /// <summary>A document before a change. Afterwards it knows what the change did and raises Rhino's events for that.</summary>
    private sealed class Picture
    {
        private static readonly global::Rhino.FileIO.SerializationOptions Options = new();
        private readonly Dictionary<Guid, (RhinoObject Object, uint Serial, ObjectAttributes Attributes, string Text)> _objects;
        private readonly Dictionary<int, (Layer Copy, string Text)> _layers;
        private readonly Dictionary<int, string> _definitions, _materials, _patterns;
        private readonly string _properties;
        internal Picture(RhinoDoc doc)
        {
            _objects = Objects(doc).ToDictionary(o => o.Id, o => (o, o.RuntimeSerialNumber, o.Attributes.Duplicate(), o.Attributes.ToJSON(Options) + o.Attributes.MaterialIndex));
            _layers = doc.Layers.Where(l => !l.IsDeleted).ToDictionary(l => l.Index, l => (RhinoEvents.Copy(l), Text(l)));
            _definitions = doc.InstanceDefinitions.Where(d => d is { IsDeleted: false }).ToDictionary(d => d.Index, d => string.Join(",", d.GetObjects().Select(o => o.RuntimeSerialNumber)));
            _materials = doc.Materials.Where(m => !m.IsDeleted).ToDictionary(m => m.Index, m => m.ToJSON(Options));
            _patterns = doc.HatchPatterns.Where(p => !p.IsDeleted).ToDictionary(p => p.Index, p => p.ToJSON(Options));
            _properties = doc.ModelAbsoluteTolerance + " " + doc.ModelUnitSystem;
        }
        private static IEnumerable<RhinoObject> Objects(RhinoDoc doc) => doc.Objects.GetObjectList(new ObjectEnumeratorSettings { NormalObjects = true, LockedObjects = true, HiddenObjects = true });
        // A file does not say everything: the number of a material is only the document's.
        private static string Text(Layer layer) => layer.ToJSON(Options) + layer.IsVisible + layer.RenderMaterialIndex;

        internal void RaiseChanges(RhinoDoc doc)
        {
            var now = new Picture(doc);
            foreach (var (id, old) in _objects)
                if (!now._objects.TryGetValue(id, out var changed)) RhinoEvents.Deleted(doc, old.Object);
                else if (changed.Serial != old.Serial) RhinoEvents.Replaced(doc, old.Object, changed.Object);
                else if (changed.Text != old.Text) RhinoEvents.AttributesChanged(doc, changed.Object, old.Attributes);
            foreach (var (id, added) in now._objects) if (!_objects.ContainsKey(id)) RhinoEvents.Added(doc, added.Object);
            foreach (var (index, layer) in now._layers) if (_layers.TryGetValue(index, out var old) && old.Text != layer.Text) RhinoEvents.LayerChanged(doc, LayerTableEventType.Modified, index, old.Copy);
            foreach (var (index, members) in now._definitions) if (_definitions.GetValueOrDefault(index) != members) RhinoEvents.DefinitionChanged(doc, InstanceDefinitionTableEventType.Modified, index);
            foreach (var (index, material) in now._materials) if (_materials.GetValueOrDefault(index) != material) RhinoEvents.MaterialChanged(doc, MaterialTableEventType.Modified, index);
            foreach (var (index, pattern) in now._patterns) if (_patterns.GetValueOrDefault(index) != pattern) RhinoEvents.HatchPatternChanged(doc, HatchPatternTableEventType.Modified, index);
            if (now._properties != _properties) RhinoEvents.PropertiesChanged(doc);
        }
    }
}
