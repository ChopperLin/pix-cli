// pix-cli work graph fixture shaders (lib_6_8, compiled at build time with dxc). Used only with
// FIXTURE_WORK_GRAPH=1. Every value here is part of the oracle in README.md.

RWStructuredBuffer<uint> wgOut : register(u0);

struct EntryRecord
{
    uint base; // 100
};

struct LeafRecord
{
    uint index;
    uint value;
};

// Entry node: one thread group of 4 threads; each thread emits one record to WgLeaf.
[Shader("node")]
[NodeLaunch("broadcasting")]
[NodeIsProgramEntry]
[NodeDispatchGrid(1, 1, 1)]
[NumThreads(4, 1, 1)]
void WgEntry(
    DispatchNodeInputRecord<EntryRecord> input,
    [MaxRecords(4)] NodeOutput<LeafRecord> WgLeaf,
    uint tid : SV_GroupThreadID)
{
    ThreadNodeOutputRecords<LeafRecord> rec = WgLeaf.GetThreadNodeOutputRecords(1);
    rec.Get().index = tid;
    rec.Get().value = input.Get().base + tid * 10;
    rec.OutputComplete();
}

// Leaf node: one thread per record; wgOut[i] = 100 + 10 * i for i in [0, 4).
[Shader("node")]
[NodeLaunch("thread")]
void WgLeaf(ThreadNodeInputRecord<LeafRecord> input)
{
    wgOut[input.Get().index] = input.Get().value;
}
