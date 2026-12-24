using System.Globalization;
using System.Text;

namespace SVL.Core.Platform.Services;

public enum PcShaderStage
{
    Shadow = 0,
    DofDepth = 1,
    SceneLight = 2,
    DofTotal = 3,
    WaterRefl = 4,
    WaterSurf = 5,
    Composite = 6,
    Present = 7,
    Count = 8
}

/// <summary>
/// 零堆分配的 DynamicShader / 呈现阶段耗时统计器（记录窗口内各阶段最大耗时与调用次数）。
/// </summary>
public sealed class PcShaderStageStats
{
    private readonly long[] _maxTicks = new long[(int)PcShaderStage.Count];
    private readonly int[] _calls = new int[(int)PcShaderStage.Count];
    private bool _hasAnySamples;

    public bool HasAnySamples => _hasAnySamples;

    public void Record(PcShaderStage stage, long elapsedTicks)
    {
        var index = (int)stage;
        if ((uint)index >= (uint)PcShaderStage.Count || elapsedTicks <= 0)
            return;

        _calls[index]++;
        if (elapsedTicks > _maxTicks[index])
            _maxTicks[index] = elapsedTicks;
        _hasAnySamples = true;
    }

    public long GetMaxTicks(PcShaderStage stage)
    {
        var index = (int)stage;
        return (uint)index < (uint)PcShaderStage.Count ? _maxTicks[index] : 0;
    }

    public int GetCalls(PcShaderStage stage)
    {
        var index = (int)stage;
        return (uint)index < (uint)PcShaderStage.Count ? _calls[index] : 0;
    }

    public void Reset()
    {
        Array.Clear(_maxTicks);
        Array.Clear(_calls);
        _hasAnySamples = false;
    }

    public string FormatMaxMs(long stopwatchFrequency)
    {
        if (!_hasAnySamples || stopwatchFrequency <= 0)
            return string.Empty;

        var msPerTick = 1000.0 / stopwatchFrequency;
        var sb = new StringBuilder(96);
        for (var i = 0; i < (int)PcShaderStage.Count; i++)
        {
            if (_calls[i] <= 0)
                continue;
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(LabelOf((PcShaderStage)i));
            sb.Append('=');
            sb.Append((_maxTicks[i] * msPerTick).ToString("F1", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static string LabelOf(PcShaderStage stage) => stage switch
    {
        PcShaderStage.Shadow => "shadow",
        PcShaderStage.DofDepth => "depth",
        PcShaderStage.SceneLight => "light",
        PcShaderStage.DofTotal => "dof",
        PcShaderStage.WaterRefl => "waterR",
        PcShaderStage.WaterSurf => "waterS",
        PcShaderStage.Composite => "comp",
        PcShaderStage.Present => "present",
        _ => "unknown"
    };
}
