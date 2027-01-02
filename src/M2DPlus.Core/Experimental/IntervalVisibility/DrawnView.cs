using M2DPlus.Core.Experimental.SurfaceMeshing;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

/// <summary>Where a point goes: its new x is Xx x + Xy y + Xz z + X, and so on.</summary>
public readonly record struct Affine(double Xx, double Xy, double Xz, double X, double Yx, double Yy, double Yz, double Y, double Zx, double Zy, double Zz, double Z)
{
    public static readonly Affine Identity = new(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0);

    public double Determinant => Xx * (Yy * Zz - Yz * Zy) - Xy * (Yx * Zz - Yz * Zx) + Xz * (Yx * Zy - Yy * Zx);

    /// <summary>First the other one, then this one.</summary>
    public Affine After(in Affine o) => new(
        Xx * o.Xx + Xy * o.Yx + Xz * o.Zx, Xx * o.Xy + Xy * o.Yy + Xz * o.Zy, Xx * o.Xz + Xy * o.Yz + Xz * o.Zz, Xx * o.X + Xy * o.Y + Xz * o.Z + X,
        Yx * o.Xx + Yy * o.Yx + Yz * o.Zx, Yx * o.Xy + Yy * o.Yy + Yz * o.Zy, Yx * o.Xz + Yy * o.Yz + Yz * o.Zz, Yx * o.X + Yy * o.Y + Yz * o.Z + Y,
        Zx * o.Xx + Zy * o.Yx + Zz * o.Zx, Zx * o.Xy + Zy * o.Yy + Zz * o.Zy, Zx * o.Xz + Zy * o.Yz + Zz * o.Zz, Zx * o.X + Zy * o.Y + Zz * o.Z + Z);

    /// <summary>The same body, moved or in another form.</summary>
    public BodyData Moved(BodyData body)
    {
        var size = Math.Cbrt(Math.Abs(Determinant)); var at = this;
        double[] Points(double[] p)
        {
            var q = new double[p.Length]; var (a, w) = (at, 0d);
            for (var i = 0; i < p.Length; i += 4)
            {
                double x = p[i], y = p[i + 1], z = p[i + 2]; w = p[i + 3];
                q[i] = a.Xx * x + a.Xy * y + a.Xz * z + a.X * w; q[i + 1] = a.Yx * x + a.Yy * y + a.Yz * z + a.Y * w; q[i + 2] = a.Zx * x + a.Zy * y + a.Zz * z + a.Z * w; q[i + 3] = w;
            }
            return q;
        }
        return new([.. body.Edges.Select(e => new EdgeData(e.Curve with { Points = Points(e.Curve.Points) }, e.Tolerance * size))],
            [.. body.Faces.Select(f => f with { Surface = f.Surface with { Points = Points(f.Surface.Points) } })]);
    }
}

/// <summary>A parallel view and what is asked of it. In the view X runs right, Y up and Z towards the viewer. Its zero is where the model has
/// it, so a view does not change when the model grows.</summary>
/// <param name="Turn">From the model into the view. It only turns.</param>
/// <param name="Cut">The height of the plane that cuts: what is above it is taken away. Infinite when nothing is cut.</param>
/// <param name="Far">The height where the view ends, or minus infinity.</param>
/// <param name="X0">The rectangle that is drawn. Infinite without a crop.</param>
/// <param name="Tolerance">A surface this little in front of a line is flush with it.</param>
/// <param name="Mesh">How far triangles may lie from their surface. Lines this close together are one line.</param>
/// <param name="FreeCurve">How far under a surface a curve that belongs to no face may lie and still be seen.</param>
/// <param name="CutOnly">Nothing beyond the plane is drawn.</param>
/// <param name="FarLines">Draws a line where the far end cuts an object.</param>
public sealed record DrawnView(Affine Turn, double Cut, double Far, double X0, double Y0, double X1, double Y1, double Tolerance, double Mesh, double FreeCurve,
    bool Hidden, bool Tangents = false, bool Seams = false, bool CutOnly = false, bool FarLines = false)
{
    /// <summary>The same view for what the plane leaves alone.</summary>
    public DrawnView Uncut() => this with { Cut = double.PositiveInfinity, Far = double.NegativeInfinity };

    /// <summary>Whether what lies within a box can be in the view. What only touches one of its planes is: a face that lies in the plane is seen.</summary>
    /// <param name="place">From the object into the model.</param>
    /// <param name="top">Its greatest height.</param>
    public bool Reaches(in Affine place, (double X, double Y, double Z) from, (double X, double Y, double Z) to, out double top)
    {
        var at = Turn.After(place); var t = Tolerance;
        (double From, double To) Range(double x, double y, double z, double o)
        {
            double c = (x * (from.X + to.X) + y * (from.Y + to.Y) + z * (from.Z + to.Z)) / 2 + o, r = (Math.Abs(x) * (to.X - from.X) + Math.Abs(y) * (to.Y - from.Y) + Math.Abs(z) * (to.Z - from.Z)) / 2;
            return (c - r, c + r);
        }
        var across = Range(at.Xx, at.Xy, at.Xz, at.X); var up = Range(at.Yx, at.Yy, at.Yz, at.Y); var high = Range(at.Zx, at.Zy, at.Zz, at.Z); top = high.To;
        return !(across.To < X0 - t || across.From > X1 + t || up.To < Y0 - t || up.From > Y1 + t ||
            high.From > Cut + t || high.To < Far - t);
    }
}
