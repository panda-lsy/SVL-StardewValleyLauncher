namespace SVL.Core.Platform.Services;

/// <summary>
/// 描述流式 Ring VBO 的一次切片分配结果。
/// </summary>
/// <param name="BaseVertex">本次写入在 Ring VBO 中的起始顶点索引。</param>
/// <param name="ShouldOrphan">为 true 时需先通过 glBufferData(NULL) orphan 整块缓冲区以避免同步等待。</param>
public readonly record struct RingSlice(int BaseVertex, bool ShouldOrphan);

/// <summary>
/// 描述持久映射多段环形缓冲区（GL_EXT_buffer_storage）的一次切片分配结果。
/// </summary>
/// <param name="BaseVertex">本次写入在总环形缓冲区中的起始顶点索引。</param>
/// <param name="CompletedSegment">刚写完、需插入 GPU fence 的旧段索引；-1 表示未切换段。</param>
/// <param name="WaitSegment">即将复用、需等待旧 fence 完成的新段索引；-1 表示仍在当前段内。</param>
public readonly record struct PersistentSlice(int BaseVertex, int CompletedSegment, int WaitSegment);

/// <summary>
/// GLES 流式 Ring VBO 与静态 Quad 索引缓冲区的纯数学辅助工具。
/// </summary>
public static class PcGlesRingBufferMath
{
    public const int DefaultMaxStaticQuads = 16_384;

    /// <summary>
    /// 从线性环形顶点缓冲区中分配连续 <paramref name="vertexCount"/> 个顶点槽位。
    /// 当游标无效或剩余空间不足时，回绕至 0 并要求 orphan。
    /// </summary>
    public static RingSlice AllocateSlice(ref int cursorVertices, int capacityVertices, int vertexCount)
    {
        if (capacityVertices <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityVertices), "容量必须大于 0。");
        if (vertexCount <= 0 || vertexCount > capacityVertices)
            throw new ArgumentOutOfRangeException(nameof(vertexCount), "顶点数必须在 [1, capacityVertices] 范围内。");

        var shouldOrphan = false;
        if (cursorVertices < 0 || cursorVertices + vertexCount > capacityVertices)
        {
            cursorVertices = 0;
            shouldOrphan = true;
        }

        var baseVertex = cursorVertices;
        cursorVertices += vertexCount;
        return new RingSlice(baseVertex, shouldOrphan);
    }

    /// <summary>
    /// 从多段持久映射环形缓冲区中分配连续 <paramref name="vertexCount"/> 个顶点槽位。
    /// 保证单次绘制绝不跨段边界；切段时返回待插入 fence 的旧段与待等待 fence 的新段。
    /// </summary>
    public static PersistentSlice AllocatePersistentSlice(
        ref int cursorVertices,
        int segmentVertices,
        int segmentCount,
        int vertexCount)
    {
        if (segmentVertices <= 0)
            throw new ArgumentOutOfRangeException(nameof(segmentVertices), "单段容量必须大于 0。");
        if (segmentCount < 2)
            throw new ArgumentOutOfRangeException(nameof(segmentCount), "段数必须至少为 2。");
        if (vertexCount <= 0 || vertexCount > segmentVertices)
            throw new ArgumentOutOfRangeException(nameof(vertexCount), "顶点数必须在 [1, segmentVertices] 范围内。");

        var totalCapacity = checked(segmentVertices * segmentCount);
        if (cursorVertices < 0 || cursorVertices > totalCapacity)
        {
            cursorVertices = vertexCount;
            return new PersistentSlice(0, CompletedSegment: -1, WaitSegment: 0);
        }

        // 游标指向下一个空位。恰好写满一段时，最后一次提交仍属于前一段；
        // 必须等下一次分配才为它插入 fence，最后一段回绕时同理。
        var seg = cursorVertices == 0 ? 0 : (cursorVertices - 1) / segmentVertices;
        var offsetInSeg = cursorVertices - seg * segmentVertices;
        if (vertexCount <= segmentVertices - offsetInSeg)
        {
            var baseVertex = cursorVertices;
            cursorVertices += vertexCount;
            return new PersistentSlice(baseVertex, CompletedSegment: -1, WaitSegment: -1);
        }

        var nextSeg = (seg + 1) % segmentCount;
        var nextBase = nextSeg * segmentVertices;
        cursorVertices = nextBase + vertexCount;
        return new PersistentSlice(nextBase, CompletedSegment: seg, WaitSegment: nextSeg);
    }

    /// <summary>
    /// 生成与 MonoGame SpriteBatcher.EnsureArrayCapacity 完全一致的静态 Quad 三角形索引数组：
    /// 4k+0, 4k+1, 4k+2, 4k+1, 4k+3, 4k+2。
    /// </summary>
    public static short[] BuildStaticQuadIndices(int maxQuads = DefaultMaxStaticQuads)
    {
        var clamped = Math.Clamp(maxQuads, 1, DefaultMaxStaticQuads);
        var indices = new short[clamped * 6];
        for (var k = 0; k < clamped; k++)
        {
            var v = k * 4;
            var i = k * 6;
            indices[i + 0] = (short)(v + 0);
            indices[i + 1] = (short)(v + 1);
            indices[i + 2] = (short)(v + 2);
            indices[i + 3] = (short)(v + 1);
            indices[i + 4] = (short)(v + 3);
            indices[i + 5] = (short)(v + 2);
        }
        return indices;
    }
}
