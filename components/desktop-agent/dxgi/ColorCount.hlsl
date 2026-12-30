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

#ifdef MOMENTS
// Each 4-connected component has at least one pixel with no north or
// west neighbour. Exactly one such root proves a single component.
bool matches(uint2 p)
{
    int3 rgb = int3(pixels.Load(int3(p, 0)).rgb * 255.0 + 0.5);
    return all(abs(rgb - target) <= tolerance);
}
groupshared uint4 moments[256];
#elif defined(TRACK)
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
#ifdef MOMENTS
    uint root = hit;
    if (hit)
    {
        if (pos.x > 0 && matches(pos.xy - uint2(1,0))) root = 0;
        if (pos.y > 0 && matches(pos.xy - uint2(0,1))) root = 0;
    }
    moments[lane] = uint4(hit, hit * pos.x, hit * pos.y, root);
    [unroll]
    for (uint step = 128; step > 0; step >>= 1)
    {
        GroupMemoryBarrierWithGroupSync();
        if (lane < step) moments[lane] += moments[lane + step];
    }
    if (lane == 0 && moments[0].x != 0)
    {
        InterlockedAdd(count[0], moments[0].x);
        InterlockedAdd(count[1], moments[0].y);
        InterlockedAdd(count[2], moments[0].z);
        InterlockedAdd(count[3], moments[0].w);
    }
#elif defined(TRACK)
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
