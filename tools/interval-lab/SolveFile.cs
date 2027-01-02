using M2DPlus.Core.Experimental.IntervalVisibility;
using static M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer;

/// <summary>What the M2D+ engine is given for one view, on disk, so that it can be measured without Rhino. Development only: the files
/// hold model geometry and stay outside git.</summary>
internal static class SolveFile
{
    private const string Magic = "M2D solve 1";

    internal static void Write(string path, Triangle[] triangles, IReadOnlyList<IntervalLine> lines, double tolerance)
    {
        using var w = new BinaryWriter(new BufferedStream(File.Create(path), 1 << 20));
        void Corner(Vertex v) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }
        w.Write(Magic); w.Write(tolerance); w.Write(triangles.Length); w.Write(lines.Count);
        foreach (var t in triangles) { Corner(t.A); Corner(t.B); Corner(t.C); w.Write(t.Face); }
        foreach (var line in lines)
        {
            w.Write(line.Points.Length); foreach (var x in line.Points) w.Write(x);
            w.Write(line.FaceA); w.Write(line.FaceB); w.Write(line.OwnError); w.Write(line.Outline);
        }
    }

    internal static (Triangle[] Triangles, IntervalLine[] Lines, double Tolerance) Read(string path)
    {
        using var r = new BinaryReader(new BufferedStream(File.OpenRead(path), 1 << 20));
        if (r.ReadString() != Magic) throw new InvalidDataException("Not a solve file: " + path);
        Vertex Corner() => new(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
        double[] Numbers() { var a = new double[r.ReadInt32()]; for (var i = 0; i < a.Length; i++) a[i] = r.ReadDouble(); return a; }
        var tolerance = r.ReadDouble(); var triangles = new Triangle[r.ReadInt32()]; var lines = new IntervalLine[r.ReadInt32()];
        for (var i = 0; i < triangles.Length; i++) triangles[i] = new(Corner(), Corner(), Corner(), r.ReadInt32());
        for (var i = 0; i < lines.Length; i++) lines[i] = new(Numbers(), r.ReadInt32(), r.ReadInt32(), r.ReadDouble(), r.ReadBoolean());
        return (triangles, lines, tolerance);
    }
}
