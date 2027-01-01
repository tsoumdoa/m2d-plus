using System.Runtime.CompilerServices;
using Triangle = M2DPlus.Core.Experimental.RasterVisibility.RasterBuffer.Triangle;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace M2DPlus.Core.Experimental.IntervalVisibility;

public sealed partial class IntervalEngine
{
    /// <summary>One completed grid. Contains only hidden parameter ranges and digests, never scene objects.</summary>
    public sealed class CellCache
    {
        internal sealed record Entry(byte[] Digest, Part[] Hidden);
        internal sealed record Snapshot(Entry?[] Entries, int Hits);
        internal sealed class Pass(Snapshot snapshot, int count)
        {
            internal readonly Snapshot Before = snapshot;
            internal readonly Entry?[] Next = new Entry?[count];
            internal int Hits;
            internal long Bytes = 32 + count * 8L;
        }
        private Snapshot _current = new([], 0);
        internal Pass Begin(int count) => new(Volatile.Read(ref _current), count);
        internal void Publish(Pass pass) =>
            Interlocked.CompareExchange(ref _current, new(pass.Next, pass.Hits), pass.Before);
        public int Hits => Volatile.Read(ref _current).Hits;
        public void Clear() => Volatile.Write(ref _current, new([], 0));
    }

    private void SolveCell(CellCache.Pass pass, Worker worker, int cell, ReadOnlySpan<int> ids,
        ReadOnlySpan<Part> strokes, double ox, double oy)
    {
        // Hash exactly what Node can read, including absolute indices for tie breaking and
        // face ownership. Covers and fully hidden strokes have already been handled afresh.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<double> context = stackalloc double[] { ox, oy, _eps, _tolerance, ids.Length, strokes.Length };
        hash.AppendData(MemoryMarshal.AsBytes(context));
        hash.AppendData(MemoryMarshal.AsBytes(ids));
        hash.AppendData(MemoryMarshal.AsBytes(strokes));
        Span<byte> buffer = stackalloc byte[4096];
        AppendRecords(hash, buffer, ids, strokes);
        var digest = hash.GetHashAndReset();
        var prior = cell < pass.Before.Entries.Length ? pass.Before.Entries[cell] : null;
        var start = worker.CellStart = worker.Hidden.Count;
        if (prior is not null && digest.AsSpan().SequenceEqual(prior.Digest))
        {
            foreach (var part in prior.Hidden) Add(worker.Hidden, part);
            Interlocked.Increment(ref pass.Hits);
        }
        else
        {
            worker.Run(ids, strokes);
            prior = null;
        }
        var count = worker.Hidden.Count - start;
        if (Interlocked.Add(ref pass.Bytes, 160L + Unsafe.SizeOf<Part>() * (long)count) <= 16L << 20)
            pass.Next[cell] = prior ?? new(digest, CollectionsMarshal.AsSpan(worker.Hidden)[start..].ToArray());
    }

    private void AppendRecords(IncrementalHash hash, Span<byte> buffer, ReadOnlySpan<int> ids, ReadOnlySpan<Part> strokes)
    {
        int used = 0;
        foreach (var id in ids)
        {
            if (used + Unsafe.SizeOf<Triangle>() > buffer.Length) { _token.ThrowIfCancellationRequested(); hash.AppendData(buffer[..used]); used = 0; }
            MemoryMarshal.Write(buffer[used..], in _source[id]);
            used += Unsafe.SizeOf<Triangle>();
        }
        foreach (ref readonly var p in strokes)
        {
            if (used + Unsafe.SizeOf<Segment>() > buffer.Length) { _token.ThrowIfCancellationRequested(); hash.AppendData(buffer[..used]); used = 0; }
            MemoryMarshal.Write(buffer[used..], in _segments[p.Segment]);
            used += Unsafe.SizeOf<Segment>();
        }
        hash.AppendData(buffer[..used]);
    }
}
