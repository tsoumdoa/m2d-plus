using M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Bodies of a real model on disk, so that the mesher can be measured without Rhino. Development only: the files hold
/// model geometry and stay outside git.</summary>
internal static class BodyFile
{
    private const string Magic = "M2D bodies 1";

    internal static void Write(string path, double millimetresPerUnit, IReadOnlyList<BodyData> bodies)
    {
        using var w = new BinaryWriter(new BufferedStream(File.Create(path), 1 << 20));
        void Numbers(double[] a) { w.Write(a.Length); foreach (var x in a) w.Write(x); }
        void Curve(CurveData c) { w.Write(c.Dimension); w.Write(c.Degree); Numbers(c.Knots); Numbers(c.Points); }
        w.Write(Magic); w.Write(millimetresPerUnit); w.Write(bodies.Count);
        foreach (var body in bodies)
        {
            w.Write(body.Edges.Length);
            foreach (var edge in body.Edges) { Curve(edge.Curve); w.Write(edge.Tolerance); }
            w.Write(body.Faces.Length);
            foreach (var face in body.Faces)
            {
                var s = face.Surface;
                w.Write(s.DegreeU); w.Write(s.DegreeV); w.Write(s.CountU); w.Write(s.CountV); Numbers(s.KnotsU); Numbers(s.KnotsV); Numbers(s.Points);
                w.Write(face.Loops.Length);
                foreach (var loop in face.Loops) { w.Write(loop.Length); foreach (var trim in loop) { Curve(trim.Curve); w.Write(trim.Edge); w.Write(trim.Reversed); } }
            }
        }
    }

    internal static (double MillimetresPerUnit, BodyData[] Bodies) Read(string path)
    {
        using var r = new BinaryReader(new BufferedStream(File.OpenRead(path), 1 << 20));
        if (r.ReadString() != Magic) throw new InvalidDataException("Not a body file: " + path);
        double[] Numbers() { var a = new double[r.ReadInt32()]; for (var i = 0; i < a.Length; i++) a[i] = r.ReadDouble(); return a; }
        T[] Many<T>(Func<T> one) { var a = new T[r.ReadInt32()]; for (var i = 0; i < a.Length; i++) a[i] = one(); return a; }
        CurveData Curve() => new(r.ReadInt32(), r.ReadInt32(), Numbers(), Numbers());
        var scale = r.ReadDouble();
        return (scale, Many(() => new BodyData(
            Many(() => new EdgeData(Curve(), r.ReadDouble())),
            Many(() => new FaceData(
                new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), Numbers(), Numbers(), Numbers()),
                Many(() => Many(() => new TrimData(Curve(), r.ReadInt32(), r.ReadBoolean()))))))));
    }
}
