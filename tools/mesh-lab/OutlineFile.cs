using M2DPlus.Core.Experimental.SurfaceMeshing;

/// <summary>Rhino's outlines of the bodies in a <see cref="BodyFile"/>, in the same order, seen from several directions. Development only, as those files.</summary>
internal static class OutlineFile
{
    private const string Magic = "M2D outlines 1";

    /// <param name="Type">Rhino's SilhouetteType.</param>
    /// <param name="Component">Rhino's ComponentIndexType, and the index of that face or edge.</param>
    internal sealed record Line(string Type, string Component, int Index, CurveData Curve);

    /// <param name="Direction">x, y, z of the way the view looks.</param>
    internal sealed record View(string Name, double[] Direction, Line[][] Bodies);

    internal static void Write(string path, double tolerance, double angle, IReadOnlyList<View> views)
    {
        using var w = new BinaryWriter(new BufferedStream(File.Create(path), 1 << 20));
        void Numbers(double[] a) { w.Write(a.Length); foreach (var x in a) w.Write(x); }
        w.Write(Magic); w.Write(tolerance); w.Write(angle); w.Write(views.Count);
        foreach (var view in views)
        {
            w.Write(view.Name); Numbers(view.Direction); w.Write(view.Bodies.Length);
            foreach (var lines in view.Bodies)
            {
                w.Write(lines.Length);
                foreach (var line in lines) { w.Write(line.Type); w.Write(line.Component); w.Write(line.Index); w.Write(line.Curve.Degree); Numbers(line.Curve.Knots); Numbers(line.Curve.Points); }
            }
        }
    }

    internal static (double Tolerance, double Angle, View[] Views) Read(string path)
    {
        using var r = new BinaryReader(new BufferedStream(File.OpenRead(path), 1 << 20));
        if (r.ReadString() != Magic) throw new InvalidDataException("Not an outline file: " + path);
        double[] Numbers() { var a = new double[r.ReadInt32()]; for (var i = 0; i < a.Length; i++) a[i] = r.ReadDouble(); return a; }
        T[] Many<T>(Func<T> one) { var a = new T[r.ReadInt32()]; for (var i = 0; i < a.Length; i++) a[i] = one(); return a; }
        return (r.ReadDouble(), r.ReadDouble(), Many(() => new View(r.ReadString(), Numbers(),
            Many(() => Many(() => new Line(r.ReadString(), r.ReadString(), r.ReadInt32(), new(3, r.ReadInt32(), Numbers(), Numbers())))))));
    }
}
