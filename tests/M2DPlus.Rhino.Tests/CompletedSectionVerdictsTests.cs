using M2DPlus.Rhino.Sections;
using Xunit;

namespace M2DPlus.Rhino.Tests;

public sealed class CompletedSectionVerdictsTests
{
    [Fact] public void DocumentCloseOnlyForgetsItsEntriesAndRejectsLateAndPostClearRefill()
    {
        var store = new CompletedSectionVerdicts(); store.RegisterDocument(1); store.RegisterDocument(2);
        var epoch = store.Epoch;
        store.Remember("a", new("", true), epoch, 1); store.Remember("b", new("", true), epoch, 2);
        Assert.True(store.ForgetDocument(1)); Assert.False(store.ForgetDocument(1));
        Assert.Equal(epoch, store.Epoch); Assert.Equal(1, store.Count);
        Assert.False(store.TryGet("a", epoch, out _, 1)); Assert.True(store.TryGet("b", epoch, out _, 2));
        store.Remember("late", new("", true), epoch, 1); Assert.Equal(1, store.Count);
        store.Clear(); store.RegisterDocument(1); store.Remember("closed-after-clear", new("", true), store.Epoch, 1);
        Assert.Equal(0, store.Count);
    }
    [Fact] public void DocumentBookkeepingIsBoundedAndUnknownDocumentsDoNotCacheAtCapacity()
    {
        var store = new CompletedSectionVerdicts();
        for (uint i = 1; i <= CompletedSectionVerdicts.MaximumDocuments + 1; i++) store.RegisterDocument(i);
        store.Remember("over-cap", new("", true), store.Epoch, CompletedSectionVerdicts.MaximumDocuments + 1);
        Assert.Equal(0, store.Count);
        store.Remember("known", new("", true), store.Epoch, 1); Assert.Equal(1, store.Count);
    }
    [Fact] public async Task BackgroundWorkerFaultsAreObservedAndLogged()
    {
        var logs = new List<string>();
        await Services.WorkerBackgroundTasks.Observe(Task.FromException(new IOException("injected retirement failure")), "Clear", logs.Add);
        var message = Assert.Single(logs); Assert.Contains("Clear", message); Assert.Contains("injected retirement failure", message);
    }
    [Fact] public void OnlyExplicitReusableCompletedValuesAreRetained()
    {
        var store = new CompletedSectionVerdicts(); var epoch = store.Epoch;
        store.Remember("valid", new("", true), epoch);
        store.Remember("refusal", new("deterministic refusal", true), epoch);
        store.Remember("failed", new("", false), epoch);
        Assert.Equal(2, store.Count);
        Assert.True(store.TryGet("valid", epoch, out var valid)); Assert.True(valid.Reusable); Assert.Equal("", valid.Message);
        Assert.True(store.TryGet("refusal", epoch, out var refusal)); Assert.Equal("deterministic refusal", refusal.Message);
        Assert.False(store.TryGet("failed", epoch, out _));
    }
    [Fact] public void ClosedAndUntrackedDocumentsCannotBorrowDrawingGeometry()
    {
        var store = new CompletedSectionVerdicts();
        Assert.Null(store.GeometryStore(7, store.Epoch));
        store.RegisterDocument(7);
        Assert.True(store.ForgetDocument(7));
        store.RegisterDocument(7);
        Assert.Null(store.GeometryStore(7, store.Epoch));
        var epoch = store.Epoch;
        store.Clear();
        Assert.Null(store.GeometryStore(0, epoch));
    }

    [Fact] public void ClearRejectsOldLookupsAndWorkCompletingAfterClear()
    {
        var store = new CompletedSectionVerdicts(); var epoch = store.Epoch;
        store.Remember("before", new("old refusal", true), epoch); store.Clear();
        Assert.Equal(0, store.Count); Assert.Equal(0, store.RetainedBytes);
        store.Remember("late", new("", true), epoch);
        Assert.Equal(0, store.Count); Assert.False(store.TryGet("before", epoch, out _));
        store.Remember("before", new("current", true), store.Epoch);
        Assert.False(store.TryGet("before", epoch, out _));
        Assert.True(store.TryGet("before", store.Epoch, out var current)); Assert.Equal("current", current.Message);
        Assert.Equal(0, new CompletedSectionVerdicts().Count); // Restart has no shared/static state.
    }
    [Fact] public void EntryAndByteCapsEvictTheLeastRecentlyUsedCompletedValue()
    {
        var store = new CompletedSectionVerdicts(maximumBytes: 1024, maximumEntries: 2); var epoch = store.Epoch;
        store.Remember("a", new("", true), epoch); store.Remember("b", new("", true), epoch);
        Assert.True(store.TryGet("a", epoch, out _)); store.Remember("c", new("", true), epoch);
        Assert.False(store.TryGet("b", epoch, out _)); Assert.True(store.TryGet("a", epoch, out _));
        Assert.True(store.TryGet("c", epoch, out _)); Assert.Equal(2, store.Count); Assert.InRange(store.RetainedBytes, 1, 1024);
        store.Remember("oversize", new(new string('x', 1024), true), epoch);
        Assert.Equal(2, store.Count); Assert.False(store.TryGet("oversize", epoch, out _));
        var bytes = new CompletedSectionVerdicts(maximumBytes: 300);
        bytes.Remember("a", new("", true), bytes.Epoch); bytes.Remember("b", new("", true), bytes.Epoch);
        Assert.Equal(1, bytes.Count); Assert.InRange(bytes.RetainedBytes, 1, 300);
        Assert.False(bytes.TryGet("a", bytes.Epoch, out _)); Assert.True(bytes.TryGet("b", bytes.Epoch, out _));
    }
    [Fact] public void ConcurrentClearAndCompletionCannotRepopulateAnOldEpoch()
    {
        var store = new CompletedSectionVerdicts(); var epoch = store.Epoch;
        Parallel.For(0, 1000, i => { if (i == 500) store.Clear(); store.Remember(i.ToString(), new("", true), epoch); });
        Assert.Equal(0, store.Count); Assert.Equal(0, store.RetainedBytes);
    }
}
