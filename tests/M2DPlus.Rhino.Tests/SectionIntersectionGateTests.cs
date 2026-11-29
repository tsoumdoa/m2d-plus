using M2DPlus.Rhino.Sections;
using Xunit;

namespace M2DPlus.Rhino.Tests;

// Managed tests: no RhinoCore or licence. Run in Release as well as Debug.
public sealed class SectionIntersectionGateTests
{
    [Fact]
    public void ReentrantScopesReleaseAfterRejectedExceptionFilter()
    {
        var gate = new SectionIntersectionGate(TimeSpan.FromMilliseconds(100));
        try
        {
            try
            {
                using var outer = gate.Enter();
                using var inner = gate.Enter();
                Assert.True(gate.IsEntered);
                throw new FormatException("rejected by filter");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        }
        catch (FormatException) { }
        Assert.False(gate.IsEntered);
        Exception? failure = null;
        var other = new Thread(() => { try { using var scope = gate.Enter(); } catch (Exception ex) { failure = ex; } }) { IsBackground = true };
        other.Start(); Assert.True(other.Join(TimeSpan.FromSeconds(2))); Assert.Null(failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerFailureStaysLatchedAfterDeadOrFiniteOwner(bool abandoned)
        => await CheckOwner(abandoned, worker: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InProcessRecoversOnlyAfterFiniteOwnerReleases(bool abandoned)
        => await CheckOwner(abandoned, worker: false);

    private static async Task CheckOwner(bool abandoned, bool worker)
    {
        var gate = new SectionIntersectionGate(TimeSpan.FromMilliseconds(500), worker);
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            var scope = gate.Enter();
            ready.Set();
            if (abandoned) return; // Deliberately orphan this test's private monitor.
            release.Wait(); scope.Dispose();
        }) { IsBackground = true };
        owner.Start(); Assert.True(ready.Wait(TimeSpan.FromSeconds(2)));
        try
        {
            var call = Task.Run(() => Assert.Throws<SectionIntersectionGateException>(() => gate.Enter()));
            var error = await call.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("section intersection gate", error.Message);
            Assert.NotNull(gate.Failure);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 4; i++)
                Assert.Throws<SectionIntersectionGateException>(() => gate.Enter());
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1), "A failed gate repeated its full acquisition timeout.");
        }
        finally { release.Set(); Assert.True(owner.Join(TimeSpan.FromSeconds(2))); }
        if (worker || abandoned) Assert.Throws<SectionIntersectionGateException>(() => gate.Enter());
        else
        {
            using (gate.Enter()) Assert.True(gate.IsEntered);
            Assert.Null(gate.Failure);
            Assert.False(gate.IsEntered);
        }
    }

    [Fact]
    public void RecordedOwnerCannotClearFailureByReenteringEvenAfterDepthReachesZero()
    {
        var gate = new SectionIntersectionGate(TimeSpan.FromMilliseconds(100), worker: false);
        using var ready = new ManualResetEventSlim();
        using var retry = new ManualResetEventSlim();
        var nestedRejected = false; var formerOwnerRejected = false; Exception? failure = null;
        bool Reject()
        {
            try { using var scope = gate.Enter(); return false; }
            catch (SectionIntersectionGateException) { return true; }
        }
        var owner = new Thread(() =>
        {
            try
            {
                using (gate.Enter()) { ready.Set(); retry.Wait(); nestedRejected = Reject(); }
                formerOwnerRejected = Reject();
            }
            catch (Exception ex) { failure = ex; ready.Set(); }
        }) { IsBackground = true };
        owner.Start(); Assert.True(ready.Wait(TimeSpan.FromSeconds(2)));
        try { Assert.Throws<SectionIntersectionGateException>(() => gate.Enter()); }
        finally { retry.Set(); Assert.True(owner.Join(TimeSpan.FromSeconds(2))); }
        Assert.Null(failure); Assert.True(nestedRejected); Assert.True(formerOwnerRejected);
        using (gate.Enter()) Assert.True(gate.IsEntered);
        Assert.Null(gate.Failure);
    }
}
