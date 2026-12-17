Texture2D<float4> pixels : register(t0);
RWBuffer<uint> count : register(u0);
cbuffer Options : register(b0)
{
    uint2 size;
    int tolerance;
    uint reserved;
    int3 target;
    uint padding;
};

#ifdef TRACK
groupshared uint tileCount;
groupshared uint tileBase;
#else
groupshared uint sums[256];
#endif

[numthreads(16,16,1)]
void main(uint3 pos : SV_DispatchThreadID, uint lane : SV_GroupIndex)
{
    uint hit = 0;
    if (all(pos.xy < size))
    {
        int3 rgb = int3(pixels.Load(int3(pos.xy, 0)).rgb * 255.0 + 0.5);
        hit = all(abs(rgb - target) <= tolerance) ? 1 : 0;
    }
#ifdef TRACK
    // Reserve one contiguous segment per tile. Keep counting beyond the
    // payload capacity so callers can detect overflow without using a prefix.
    if (lane == 0) tileCount = 0;
    GroupMemoryBarrierWithGroupSync();
    uint local = 0;
    if (hit) InterlockedAdd(tileCount, 1, local);
    GroupMemoryBarrierWithGroupSync();
    if (lane == 0 && tileCount) InterlockedAdd(count[0], tileCount, tileBase);
    GroupMemoryBarrierWithGroupSync();
    if (hit && tileBase + local < reserved)
        count[1 + tileBase + local] = pos.x | (pos.y << 16);
#else
    sums[lane] = hit;
    [unroll]
    for (uint step = 128; step > 0; step >>= 1)
    {
        GroupMemoryBarrierWithGroupSync();
        if (lane < step) sums[lane] += sums[lane + step];
    }
    if (lane == 0 && sums[0] != 0) InterlockedAdd(count[0], sums[0]);
#endif
}
