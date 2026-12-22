using M2DPlus.Core.Experimental.IntervalVisibility;
using M2DPlus.Rhino.Services;

namespace M2DPlus.Rhino.Experimental.IntervalVisibility;

/// <summary>Only opt-in M2D+ run/progress history keys add this policy and exact process/assembly identity.</summary>
public static class IntervalEngineIdentity
{
    public static string Value => IntervalPolicy.Identity + "/" + WorkerCodec.Fingerprint();
}
