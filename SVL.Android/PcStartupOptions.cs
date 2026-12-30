using System.Reflection;

namespace SVL.Android;

// Resolve once in the isolated PC process, before adapting SMAPI or loading the
// game assembly. Don't rely on Android passing arbitrary runtimeconfig switches.
internal static class PcStartupOptions
{
    private static readonly string[] Names =
    [
        "SerializerWarmup", "DirectPixels", "PngWarmup", "JsonWarmup", "ManifestProbe",
        "PackWarmup", "ParallelWalk", "DllIndexes", "ModTimings", "PackSnapshot", "PixelReuse", "SmallReads",
        "ParallelFarmer", "EarlyXml", "DataReads"
    ];
#if SVL_STARTUP_FAST_PATH
    private const bool Fast = true;
#else
    private const bool Fast = false;
#endif
#if SVL_GC_NONCONCURRENT
    private const string Expected = "marksweep";
#else
    private const string Expected = "marksweep-conc";
#endif
    internal static bool ParallelXml => Fast && !Disabled("ParallelFarmer");

    internal static bool Disabled(string key) =>
        AppContext.TryGetSwitch("SVL.Disable" + key, out var disabled) && disabled;

    internal static void Configure()
    {
        var selection = typeof(PcStartupOptions).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "SvlStartupDisable")?.Value;
        var controls = selection?.Split('+') ?? [];
        foreach (var name in Names)
            // Neither concurrent Farmer emission nor overlapping with Harmony
            // improved median end-to-end startup on V2352A. Keep both opt-in.
            if (selection == "All" || controls.Contains(name) ||
                (!Fast && (name is "PackSnapshot" or "PixelReuse" or "SmallReads" or "EarlyXml" or "ParallelFarmer")))
                AppContext.SetSwitch("SVL.Disable" + name, true);

        var options = Environment.GetEnvironmentVariable("MONO_GC_PARAMS")?.Split(',');
        var observed = options?.Contains("major=marksweep") == true ? "marksweep" :
            options?.Contains("major=marksweep-conc") == true ? "marksweep-conc" : "unknown";
        var disabled = string.Join(",", Names.Where(Disabled));
        string message = $"gcBuild={Expected}; gcEnv={observed}; fastPath={Fast}; " +
            $"control={selection ?? "missing"}; disabled=[{disabled}]";
        PcSmapiLogBuffer.Session?.Write("SVL.Startup", message);
        global::Android.Util.Log.Info("SVL.PcHost", message);
    }
}
