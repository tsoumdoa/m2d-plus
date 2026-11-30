using Xunit;

namespace M2DPlus.Core.Tests;

public sealed class CompletedSetCacheTests
{
    private sealed class Value : IDisposable
    {
        internal int Disposals;
        internal bool Reusable = true;
        internal Action? OnDispose;
        public void Dispose() { Disposals++; OnDispose?.Invoke(); }
    }
    private static void Seed(CompletedSetCache<Value> cache, string[] keys, Value[] values, long[] bytes)
    {
        using var request = cache.Begin(keys, cache.Epoch);
        request.Adopt(Enumerable.Range(0, keys.Length).ToArray(), values, bytes);
        Assert.True(request.Commit(v => v.Reusable, default));
    }

    [Fact] public void FallbackAliasesBorrowTheOriginalOwnerAndRememberItsRealizationKey()
    {
        var budget = new CompletedSetBudget<Value>(100);
        using var cache = new CompletedSetCache<Value>(budget);
        var value = new Value();
        using (var seed = cache.Begin(["black"], cache.Epoch, ["geometry"]))
        {
            seed.Adopt([0], [value], [30]); Assert.True(seed.Commit(v => true, default));
        }
        var remarks = new[] { "refreshed overlap" }; string? previous = null;
        foreach (var key in new[] { "red", "red", "blue", "black" })
        {
            using var next = cache.Begin([key, key], cache.Epoch, ["geometry", "geometry"]);
            Assert.True(next.IsHit(0)); Assert.True(next.IsHit(1));
            Assert.Equal(key != "black", next.IsFallbackHit(0));
            if (key == previous) Assert.Same(remarks, next.PresentationState(0));
            else Assert.Null(next.PresentationState(0));
            Assert.Same(value, next[0]); Assert.Same(next[0], next[1]);
            next.SetPresentationState(0, remarks); next.SetPresentationState(1, remarks);
            Assert.True(next.Commit(v => true, default));
            Assert.Equal(30, budget.RetainedBytes); Assert.Equal(0, value.Disposals);
            previous = key;
        }
        using var changed = cache.Begin(["red"], cache.Epoch, ["different geometry"]);
        Assert.False(changed.IsHit(0));
        using var borrowed = cache.Begin(["red"], cache.Epoch, ["geometry"]);
        cache.Clear(); Assert.Equal(0, value.Disposals); Assert.Equal(30, budget.RetiredLeasedBytes);
        Assert.False(borrowed.Commit(v => true, default));
        borrowed.Dispose(); Assert.Equal(1, value.Disposals); Assert.Equal(0, budget.RetiredLeasedBytes);
    }

    [Fact] public void ReplacesOnlyPreviousSetAndKeepsBorrowedSibling()
    {
        var budget = new CompletedSetBudget<Value>(100);
        using var cache = new CompletedSetCache<Value>(budget);
        Value a = new(), b = new(), c = new();
        Seed(cache, ["a", "b"], [a, b], [10, 20]);
        using (var changed = cache.Begin(["c", "b"], cache.Epoch))
        {
            Assert.False(changed.IsHit(0)); Assert.True(changed.IsHit(1));
            changed.Adopt([0], [c], [30]);
            Assert.True(changed.Commit(v => v.Reusable, default));
            Assert.Equal(1, a.Disposals); Assert.Equal(0, b.Disposals);
        }
        using var undo = cache.Begin(["a", "b"], cache.Epoch);
        Assert.False(undo.IsHit(0)); Assert.True(undo.IsHit(1));
        Assert.Equal(50, budget.RetainedBytes);
    }

    [Fact] public void ClearRetiresWithoutReleasingLeasesAndEpochBlocksRepopulation()
    {
        var budget = new CompletedSetBudget<Value>(100);
        using var cache = new CompletedSetCache<Value>(budget);
        Value a = new(), b = new();
        Seed(cache, ["a"], [a], [30]);
        var request = cache.Begin(["a", "b"], cache.Epoch);
        request.Adopt([1], [b], [20]);
        Assert.Equal(20, budget.PendingBytes);
        cache.Clear();
        Assert.Equal(0, budget.RetainedBytes); Assert.Equal(30, budget.RetiredLeasedBytes);
        Assert.Same(a, request[0]); Assert.Equal(0, a.Disposals);
        Assert.False(request.Commit(v => v.Reusable, default));
        request.Dispose(); request.Dispose();
        Assert.Equal(1, a.Disposals); Assert.Equal(1, b.Disposals);
        Assert.Equal(0, budget.RetiredLeasedBytes);
        Assert.Equal(0, budget.PendingBytes);
    }

    [Fact] public void LatestSetsAcrossComponentsRemainPinnedAboveTheAccountingTarget()
    {
        var budget = new CompletedSetBudget<Value>(50);
        using var first = new CompletedSetCache<Value>(budget);
        using var second = new CompletedSetCache<Value>(budget);
        Value a = new(), b = new();
        Seed(first, ["a"], [a], [40]);
        using (var lease = first.Begin(["a"], first.Epoch))
        {
            Seed(second, ["b"], [b], [40]);
            budget.EvictAll();
            Assert.Equal(80, budget.RetainedBytes); Assert.Equal(0, budget.RetiredLeasedBytes);
            Assert.Same(a, lease[0]); Assert.Equal(0, a.Disposals);
            using var pinned = first.Begin(["a"], first.Epoch); Assert.True(pinned.IsHit(0));
            first.Clear(); Assert.Equal(40, budget.RetainedBytes); Assert.Equal(40, budget.RetiredLeasedBytes);
        }
        Assert.Equal(1, a.Disposals); Assert.Equal(0, budget.RetiredLeasedBytes);
    }

    [Fact] public void DuplicateSlotsBorrowOneOwnerAndOversizeStillServesRequest()
    {
        var budget = new CompletedSetBudget<Value>(30);
        using var cache = new CompletedSetCache<Value>(budget);
        Value a = new(), duplicate = new(), large = new();
        Seed(cache, ["a", "a"], [a, duplicate], [10, 10]);
        Assert.Equal(1, duplicate.Disposals); Assert.Equal(10, budget.RetainedBytes);
        using (var repeated = cache.Begin(["a", "a", "large"], cache.Epoch))
        {
            Assert.Same(repeated[0], repeated[1]);
            repeated.Adopt([2], [large], [40]);
            Assert.True(repeated.Commit(v => v.Reusable, default));
            Assert.Same(large, repeated[2]); Assert.Equal(0, large.Disposals);
            Assert.Equal(50, budget.RetainedBytes);
        }
        Assert.Equal(0, large.Disposals); Assert.Equal(0, a.Disposals);
    }

    [Fact] public void CancellationAndPresentationFailureCannotReplacePreviousCompletedSet()
    {
        var budget = new CompletedSetBudget<Value>(100);
        using var cache = new CompletedSetCache<Value>(budget);
        Value a = new(), b = new();
        Seed(cache, ["a"], [a], [10]);
        using (var failed = cache.Begin(["b"], cache.Epoch))
        {
            failed.Adopt([0], [b], [20]);
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            Assert.Throws<OperationCanceledException>(() => failed.Commit(v => true, cancel.Token));
        }
        Assert.Equal(1, b.Disposals); Assert.Equal(0, a.Disposals);
        using var repeat = cache.Begin(["a"], cache.Epoch); Assert.True(repeat.IsHit(0));
    }

    [Fact] public void NonReusableOutcomeMissesWithoutAnEntryCapOnCompletedSets()
    {
        var budget = new CompletedSetBudget<Value>(100);
        using var cache = new CompletedSetCache<Value>(budget);
        Value transient = new() { Reusable = false }, good = new(), extra = new();
        Seed(cache, ["transient", "good", "extra"], [transient, good, extra], [10, 10, 10]);
        using var next = cache.Begin(["transient", "good", "extra"], cache.Epoch);
        Assert.False(next.IsHit(0)); Assert.True(next.IsHit(1)); Assert.True(next.IsHit(2));
        Assert.Equal(1, transient.Disposals); Assert.Equal(0, extra.Disposals);
    }

    [Fact] public async Task ClearAndAcquisitionAcrossComponentsCannotDeadlock()
    {
        var budget = new CompletedSetBudget<Value>(100);
        using var first = new CompletedSetCache<Value>(budget);
        using var second = new CompletedSetCache<Value>(budget);
        Seed(first, ["a"], [new()], [40]); Seed(second, ["b"], [new()], [40]);
        await Task.WhenAll(Task.Run(() => { for (var i = 0; i < 1000; i++) { using var lease = first.Begin(["a"], first.Epoch); second.Clear(); } }),
            Task.Run(() => { for (var i = 0; i < 1000; i++) { using var lease = second.Begin(["b"], second.Epoch); first.Clear(); } })).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, budget.RetainedBytes); Assert.Equal(0, budget.RetiredLeasedBytes);
    }

    [Fact] public void InvalidAtomicTransferLeavesEveryValueWithItsCaller()
    {
        var budget = new CompletedSetBudget<Value>(100);
        using var cache = new CompletedSetCache<Value>(budget);
        using var request = cache.Begin(["a", "b"], cache.Epoch);
        Value a = new(), b = new();
        Assert.Throws<ArgumentException>(() => request.Adopt([0, 0], [a, b], [10, 20]));
        Assert.Equal(0, a.Disposals); Assert.Equal(0, b.Disposals); Assert.Equal(0, budget.PendingBytes);
        request.Adopt([0, 1], [a, b], [10, 20]); Assert.Equal(30, budget.PendingBytes);
        request.Dispose(); Assert.Equal(1, a.Disposals); Assert.Equal(1, b.Disposals);
        Assert.Throws<ObjectDisposedException>(() => request.Commit(_ => true, default));
        Assert.Equal(0, budget.PendingBytes); Assert.Equal(0, budget.RetiredLeasedBytes);
    }

    [Fact] public void AdvisoryEvictionCannotDiscardLatestSetsOrTheirLiveLeases()
    {
        var budget = new CompletedSetBudget<Value>(100);
        using var first = new CompletedSetCache<Value>(budget); using var second = new CompletedSetCache<Value>(budget);
        Value a = new(), b = new(), c = new();
        Seed(first, ["a", "b"], [a, b], [20, 30]); Seed(second, ["c"], [c], [40]);
        using var otherJob = second.Begin(["c"], second.Epoch);
        using var currentJob = first.Begin(["a", "changed"], first.Epoch);
        budget.EvictAll();
        Assert.Equal(90, budget.RetainedBytes); Assert.Equal(0, budget.RetiredLeasedBytes);
        Assert.Equal(0, b.Disposals); Assert.Same(a, currentJob[0]); Assert.Same(c, otherJob[0]);
        using var next = first.Begin(["a"], first.Epoch); Assert.True(next.IsHit(0));
    }

    [Fact] public void RetiredOwnersAndFinalLeasesDisposeOutsideTheAccountingLock()
    {
        var budget = new CompletedSetBudget<Value>(1);
        using var cache = new CompletedSetCache<Value>(budget);
        Value Make() => new() { OnDispose = () => Assert.True(Task.Run(() => budget.RetainedBytes).Wait(TimeSpan.FromSeconds(2))) };
        var old = Make(); Seed(cache, ["old"], [old], [10]);
        Seed(cache, ["next"], [Make()], [20]); Assert.Equal(1, old.Disposals);
        using var job = cache.Begin(["next"], cache.Epoch);
        cache.Clear(); Assert.Equal(20, budget.RetiredLeasedBytes);
        job.Dispose(); Assert.Equal(0, budget.RetiredLeasedBytes);
        using var abandoned = cache.Begin(["abandoned"], cache.Epoch);
        abandoned.Adopt([0], [Make()], [30]); abandoned.Dispose();
        Assert.Equal(0, budget.PendingBytes); Assert.Equal(0, budget.RetiredLeasedBytes);
    }
}
