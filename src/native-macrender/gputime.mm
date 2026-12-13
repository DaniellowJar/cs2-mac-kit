// Per-pass GPU timing for HDRP on Metal (diagnostic, CS2_GPU_PASSES=1; nothing runs otherwise).
// Unity's GPU recorders are unsupported on this player. Cs2Mac.GpuTimer issues a plugin event at every HDRP profiling
// scope begin/end; here each event ends Unity's current encoder and encodes a one-thread compute dispatch whose
// stage-boundary timestamp lands in a counter sample buffer. A frame's samples are resolved six frames later
// (Unity keeps at most three in flight), scopes are paired per id and summed. The extra encoders split render passes,
// so absolute numbers are inflated a little; the split between passes is what this is for.
#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsMetal.h"
#include <mach/mach_time.h>
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

extern IUnityGraphicsMetalV1 *gMtlForTimer;  // set by nvup_metalfx.mm

namespace {
const int kRing = 6, kSamples = 4096, kMaxIds = 4096;
struct Mark { uint16_t id; uint8_t end; uint16_t idx; };
id<MTLCounterSampleBuffer> gSB[kRing];
std::vector<Mark> gMarks[kRing];
int gCur = 0, gIdx = 0;
bool gInit = false, gOk = false;
id<MTLComputePipelineState> gNop;
static std::mutex &gMu = *new std::mutex;  // never destroyed (exit)
std::string gNames[kMaxIds];
double gSum[kMaxIds]; uint32_t gCnt[kMaxIds];
double gFrameSum = 0; uint32_t gFrames = 0, gDropped = 0;
double gNsPerTick = 1;
uint64_t gCpu0 = 0, gGpu0 = 0;

void Init() {
    if (gInit) return; gInit = true;
    if (!gMtlForTimer) { fprintf(stderr, "[cs2-gpu] no Metal interface\n"); return; }
    id<MTLDevice> dev = gMtlForTimer->MetalDevice();
    if (![dev supportsCounterSampling:MTLCounterSamplingPointAtStageBoundary]) { fprintf(stderr, "[cs2-gpu] no stage-boundary sampling\n"); return; }
    id<MTLCounterSet> ts = nil;
    for (id<MTLCounterSet> s in dev.counterSets) if ([s.name isEqualToString:MTLCommonCounterSetTimestamp]) ts = s;
    if (!ts) { fprintf(stderr, "[cs2-gpu] no timestamp counter set\n"); return; }
    for (int i = 0; i < kRing; i++) {
        MTLCounterSampleBufferDescriptor *d = [MTLCounterSampleBufferDescriptor new];
        d.counterSet = ts; d.sampleCount = kSamples; d.storageMode = MTLStorageModeShared;
        NSError *err = nil; gSB[i] = [dev newCounterSampleBufferWithDescriptor:d error:&err];
        if (!gSB[i]) { fprintf(stderr, "[cs2-gpu] sample buffer: %s\n", err.localizedDescription.UTF8String); return; }
    }
    NSError *err = nil;
    id<MTLLibrary> lib = [dev newLibraryWithSource:@"kernel void cs2_nop(uint i [[thread_position_in_grid]]) {}" options:nil error:&err];
    id<MTLFunction> fn = [lib newFunctionWithName:@"cs2_nop"];
    gNop = fn ? [dev newComputePipelineStateWithFunction:fn error:&err] : nil;
    if (!gNop) { fprintf(stderr, "[cs2-gpu] nop kernel: %s\n", err.localizedDescription.UTF8String); return; }
    [dev sampleTimestamps:&gCpu0 gpuTimestamp:&gGpu0];
    gOk = true;
    fprintf(stderr, "[cs2-gpu] timer ready (%d samples x %d frames)\n", kSamples, kRing);
}

void UpdateTickRate() {
    uint64_t c, g; [gMtlForTimer->MetalDevice() sampleTimestamps:&c gpuTimestamp:&g];
    if (g <= gGpu0 + 1000000) return;
    mach_timebase_info_data_t tb; mach_timebase_info(&tb);
    gNsPerTick = (double)(c - gCpu0) * tb.numer / tb.denom / (double)(g - gGpu0);
}

// Pair and sum one resolved frame.
void Process(int r) {
    auto &marks = gMarks[r];
    if (marks.empty()) return;
    int n = 0; for (auto &m : marks) n = std::max(n, (int)m.idx + 1);
    NSData *data = [gSB[r] resolveCounterRange:NSMakeRange(0, n)];
    if (!data) { marks.clear(); return; }
    const MTLCounterResultTimestamp *t = (const MTLCounterResultTimestamp *)data.bytes;
    std::unordered_map<uint16_t, std::vector<uint64_t>> open;
    uint64_t lo = UINT64_MAX, hi = 0;
    std::lock_guard<std::mutex> lk(gMu);
    for (auto &m : marks) {
        uint64_t v = t[m.idx].timestamp;
        if (v == MTLCounterErrorValue || v == 0) continue;
        lo = std::min(lo, v); hi = std::max(hi, v);
        if (!m.end) open[m.id].push_back(v);
        else if (!open[m.id].empty()) {
            uint64_t b = open[m.id].back(); open[m.id].pop_back();
            if (v >= b) { gSum[m.id] += (double)(v - b); gCnt[m.id]++; }
        }
    }
    if (hi > lo) { gFrameSum += (double)(hi - lo); gFrames++; }
    marks.clear();
}
}  // namespace

static void UNITY_INTERFACE_API OnTimerEvent(int ev, void *data) {
    Init();
    if (!gOk) return;
    uintptr_t v = (uintptr_t)data;
    if (v == 0) {  // frame boundary
        gCur = (gCur + 1) % kRing; Process(gCur); gIdx = 0;
        return;
    }
    if (gIdx >= kSamples) { gDropped++; return; }
    id<MTLCommandBuffer> cb = gMtlForTimer->CurrentCommandBuffer();
    if (!cb) return;
    gMtlForTimer->EndCurrentCommandEncoder();
    MTLComputePassDescriptor *pd = [MTLComputePassDescriptor computePassDescriptor];
    pd.sampleBufferAttachments[0].sampleBuffer = gSB[gCur];
    pd.sampleBufferAttachments[0].startOfEncoderSampleIndex = gIdx;
    pd.sampleBufferAttachments[0].endOfEncoderSampleIndex = MTLCounterDontSample;
    id<MTLComputeCommandEncoder> enc = [cb computeCommandEncoderWithDescriptor:pd];
    [enc setComputePipelineState:gNop];
    [enc dispatchThreads:MTLSizeMake(1, 1, 1) threadsPerThreadgroup:MTLSizeMake(1, 1, 1)];
    [enc endEncoding];
    gMarks[gCur].push_back({(uint16_t)(v >> 1), (uint8_t)(v & 1), (uint16_t)gIdx});
    gIdx++;
}

extern "C" {
UnityRenderingEventAndData UNITY_INTERFACE_EXPORT CS2GT_GetCallback(void) { return OnTimerEvent; }

void UNITY_INTERFACE_EXPORT CS2GT_SetName(int id, const char *name) {
    if (id <= 0 || id >= kMaxIds || !name) return;
    std::lock_guard<std::mutex> lk(gMu); gNames[id] = name;
}

// Writes "frames=N frame_ms=X | name=ms/count | ..." (ms per frame, largest first) and resets the totals.
int UNITY_INTERFACE_EXPORT CS2GT_Report(char *buf, int len) {
    if (!gOk || !buf || len <= 0) return 0;
    UpdateTickRate();
    std::lock_guard<std::mutex> lk(gMu);
    if (gFrames == 0) { snprintf(buf, len, "frames=0"); return 0; }
    std::vector<std::pair<double, int>> rows;
    for (int i = 1; i < kMaxIds; i++) if (gCnt[i]) rows.push_back({gSum[i], i});
    std::sort(rows.begin(), rows.end(), [](auto &a, auto &b) { return a.first > b.first; });
    double k = gNsPerTick / 1e6 / gFrames;
    int o = snprintf(buf, len, "frames=%u frame_ms=%.2f dropped=%u", gFrames, gFrameSum * k, gDropped);
    for (auto &r : rows) {
        if (o >= len - 96) break;
        o += snprintf(buf + o, len - o, " | %s=%.2f/%.1f", gNames[r.second].c_str(), r.first * k, (double)gCnt[r.second] / gFrames);
    }
    memset(gSum, 0, sizeof gSum); memset(gCnt, 0, sizeof gCnt); gFrameSum = 0; gFrames = 0; gDropped = 0;
    return o;
}
}
