#include <vector>
#include <string>
// MetalFX frame generation (MTLFXFrameInterpolator, macOS 26+): one generated frame between every two rendered frames.
// Inputs per rendered frame: the final drawable (copied, it becomes "previous" next frame) and the depth + motion vectors the
// MetalFX upscaler used (copied in CS2FG_OnUpscale, before HDRP's render-graph pool reuses them).
// Presentation: Unity's presentDrawable: on its frame command buffer is held back; after Unity commits that buffer a second
// command buffer on the same queue copies the drawable, interpolates prev -> current into a new drawable from the same layer,
// and presents generated then real frame, each at least half a rendered-frame interval after the one before.
// The game UI is a separate WebView above the Metal layer, so it is never interpolated.
// Off unless CS2FG_SetEnabled(1) (Mac graphics option) or CS2_FG=1.
#import <Foundation/Foundation.h>
#import <AppKit/AppKit.h>
#import <Metal/Metal.h>
#import <MetalFX/MetalFX.h>
#import <QuartzCore/QuartzCore.h>
#import <objc/runtime.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <mutex>

static void FLog(const char *fmt, ...) {
    va_list ap; va_start(ap, fmt);
    fprintf(stderr, "[cs2-fg] "); vfprintf(stderr, fmt, ap); fputc('\n', stderr);
    va_end(ap);
}

namespace {
std::mutex &gMu = *new std::mutex;  // never destroyed: the display-link thread may still run at exit
std::atomic<int> gEnabled{-1};
bool gSwizzled = false;
// camera (from managed, each frame)
float gNear = 0.1f, gFar = 1000.f, gFov = 60.f, gAspect = 16.f / 9.f;
uint32_t gScreenW = 0, gScreenH = 0;  // Unity's backbuffer (Screen.width/height); smaller than the drawable at reduced resolution
id<MTLRenderPipelineState> gDown;
id<MTLSamplerState> gLinear;
// upscaler inputs (copies), one ring entry per frame; frame N's present uses the entry its upscale wrote
struct FrameIn { id<MTLTexture> d, m; uint32_t w = 0, h = 0; float jx = 0, jy = 0; bool reset = false; };
// 12 entries (was 8): with the GPU busy (45-60 ms frames) Unity encodes up to ~9 frames ahead of the present it is
// scheduling, and frames whose entry was more than 5 behind were shown without a generated frame (ext4k-2: 453 of ~600
// frames at zoom 250/60). Entries are sized to the upscaler input (render size), not the full render targets: 12 entries
// at 1440x810 are ~170 MB, the 8 full-size ones were ~450 MB at 2880x1620.
const int kRing = 12;
FrameIn gRing[kRing];
std::atomic<long> gUpSeq{0}, gPresSeq{0};
std::atomic<int> gLagP[16], gLagU[16];  // frames the upscaler is ahead: when Unity presents / when the presenter uses the entry
id<MTLTexture> gDepth, gMotion;  // the entry in use
uint32_t gInW = 0, gInH = 0;
float gJx = 0, gJy = 0;
bool gReset = true;
// history
id<MTLTexture> gPrev, gCur, gOut;
id<MTLTexture> gPrevS, gCurS, gGenS;  // interpolation-resolution copies (generated frames are interpolated smaller, then scaled)
bool gHavePrev = false;
id gInterp = nil;  // id<MTLFXFrameInterpolator>
id<MTLCommandQueue> gQueue = nil;
dispatch_queue_t gWork = nil;
std::atomic<int> gHolds{0}, gDrops{0};
std::atomic<long long> gLockWaitNs{0}, gNextDrawNs{0}, gProcNs{0};
// Frame generation runs on its own queue, so it never waits behind Unity's next frame. Every command buffer Unity commits on
// its queue signals gEvent (incrementing); a generated frame waits for the value current when Unity presented.
id<MTLCommandQueue> gFgQueue = nil;
id<MTLSharedEvent> gEvent = nil;
std::atomic<uint64_t> gSig{0};
std::atomic<int> gExact{0};
std::atomic<int> gPDropped{0}, gLinkCalls{0}, gLinkIdle{0};
id<MTLCommandQueue> gPresQueue = nil;   // presenter: only copies finished frames to the display link's drawable
id<MTLSharedEvent> gProdEvent = nil;    // signalled by each generation command buffer when its frames are written
std::atomic<uint64_t> gProdSeq{0};
MTLPixelFormat gIF = MTLPixelFormatInvalid, gIDf = MTLPixelFormatInvalid, gIMf = MTLPixelFormatInvalid;
NSUInteger gIW = 0, gIH = 0, gOW = 0, gOH = 0;
bool gInterpFailed = false;
// pacing / stats
double gLastCommit = 0, gInterval = 1.0 / 30;
std::atomic<int> gReal{0}, gGen{0}, gShown{0};
std::atomic<long long> gTotReal{0}, gTotShown{0};  // never reset: read by the performance HUD (CS2FG_Totals)
double gStatT0 = 0;
// motion vectors in render-resolution pixels, same convention as the upscaler (x negated, y not); measured in run mvsweep-1
float gMvMul = 1.f, gMvMulY = -1.f;
id<MTLTexture> gPrevForDump;
int gMvMode = 1;
}

static bool Enabled() {
    int e = gEnabled.load();
    if (e < 0) { const char *v = getenv("CS2_FG"); e = v && atoi(v) ? 1 : 0; gEnabled = e; }
    return e == 1;
}

static id<MTLTexture> Ensure(id<MTLTexture> t, id<MTLDevice> dev, MTLPixelFormat f, NSUInteger w, NSUInteger h, MTLTextureUsage u) {
    if (t && t.pixelFormat == f && t.width == w && t.height == h && (t.usage & u) == u) return t;
    MTLTextureDescriptor *d = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:f width:w height:h mipmapped:NO];
    d.usage = u; d.storageMode = MTLStorageModePrivate;
    return [dev newTextureWithDescriptor:d];
}

// Called by the upscaler (render thread) right after it encoded MetalFX into cb; no encoder is open.
static std::atomic<int> gUpCalls{0}, gUpIgnored{0};
extern "C" void CS2FG_OnUpscale(id<MTLCommandBuffer> cb, id<MTLTexture> depth, id<MTLTexture> motion, uint32_t w, uint32_t h,
                                float jx, float jy, int reset, uint32_t outW, uint32_t outH) {
    if (!Enabled()) return;
    gUpCalls++;
    // only the main camera's upscale (largest output; a smaller one, e.g. a preview camera, would shift the frame mapping)
    static uint32_t mainArea = 0; static double mainT = 0;
    double tnow = CACurrentMediaTime();
    uint32_t area = outW * outH;
    if (area > mainArea || tnow - mainT > 1.0) { if (area >= mainArea || tnow - mainT > 1.0) { mainArea = area; } }
    if (area < mainArea) { gUpIgnored++; return; }
    mainT = tnow;
    double tl0 = CACurrentMediaTime();
    std::lock_guard<std::mutex> lk(gMu);
    gLockWaitNs += (long long)((CACurrentMediaTime() - tl0) * 1e9);
    id<MTLDevice> dev = cb.device;
    if (!gFgQueue) {
        gFgQueue = [dev newCommandQueue]; gFgQueue.label = @"cs2-fg";
        gPresQueue = [dev newCommandQueue]; gPresQueue.label = @"cs2-fg present";
        gProdEvent = [dev newSharedEvent]; gProdEvent.signaledValue = 0;
        gEvent = [dev newSharedEvent]; gEvent.signaledValue = 0;
        if (getenv("CS2_FG_SAMEQUEUE")) { gFgQueue = nil; gEvent = nil; }
        FLog("frame generation queue %s", gFgQueue ? "separate" : "shared with Unity");
    }
    gQueue = cb.commandQueue;
    MTLTextureUsage u = MTLTextureUsageShaderRead | MTLTextureUsageShaderWrite | MTLTextureUsageRenderTarget;
    FrameIn &f = gRing[gUpSeq % kRing];
    w = (uint32_t)MIN((NSUInteger)w, MIN(depth.width, motion.width)); h = (uint32_t)MIN((NSUInteger)h, MIN(depth.height, motion.height));
    if (w == 0 || h == 0) return;
    f.d = Ensure(f.d, dev, depth.pixelFormat, w, h, u);
    f.m = Ensure(f.m, dev, motion.pixelFormat, w, h, u);
    id<MTLBlitCommandEncoder> b = [cb blitCommandEncoder];
    MTLSize sz = MTLSizeMake(w, h, 1);
    [b copyFromTexture:depth sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:sz toTexture:f.d
      destinationSlice:0 destinationLevel:0 destinationOrigin:MTLOriginMake(0, 0, 0)];
    [b copyFromTexture:motion sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:sz toTexture:f.m
      destinationSlice:0 destinationLevel:0 destinationOrigin:MTLOriginMake(0, 0, 0)];
    [b endEncoding];
    f.w = w; f.h = h; f.jx = jx; f.jy = jy; f.reset = reset != 0;
    gUpSeq++;
}

static void HideOverlay();
static std::atomic<float> gGenScale{1.0f};  // interpolation size / output size (set by the Mac settings)
extern "C" __attribute__((visibility("default"))) void CS2FG_SetGenScale(float f) { if (f > 0.2f && f <= 1.f) gGenScale = f; }
extern "C" __attribute__((visibility("default"))) void CS2FG_SetEnabled(int on) { gEnabled = on ? 1 : 0; if (!on) { { std::lock_guard<std::mutex> lk(gMu); gHavePrev = false; } HideOverlay(); } }
extern "C" __attribute__((visibility("default"))) void CS2FG_SetCamera(float nearP, float farP, float fovDeg, float aspect, int w, int h) {
    gNear = nearP; gFar = farP; gFov = fovDeg; gAspect = aspect; gScreenW = w > 0 ? w : 0; gScreenH = h > 0 ? h : 0;
}
// real rendered fps, generated fps, displayed fps (presented handler) since the last call
extern "C" __attribute__((visibility("default"))) void CS2FG_Totals(long long *real, long long *shown) { *real = gTotReal.load(); *shown = gTotShown.load(); }
extern "C" __attribute__((visibility("default"))) void CS2FG_Stats(float *real, float *gen, float *shown) {
    double now = CACurrentMediaTime(), dt = gStatT0 > 0 ? now - gStatT0 : 0; gStatT0 = now;
    int r = gReal.exchange(0), g = gGen.exchange(0), s = gShown.exchange(0);
    FLog("exact frame waits %d", gExact.exchange(0));
    FLog("events: unity sig %llu (gpu %llu) prod %llu (gpu %llu)", (unsigned long long)gSig.load(), (unsigned long long)(gEvent ? gEvent.signaledValue : 0),
         (unsigned long long)gProdSeq.load(), (unsigned long long)(gProdEvent ? gProdEvent.signaledValue : 0));
    FLog("per s: upscaler lock wait %.1f ms; presenter dropped %d, display link %.0f/s (idle %.0f/s)", gLockWaitNs.exchange(0) / 1e6 / (dt > 0 ? dt : 1), gPDropped.exchange(0), gLinkCalls.exchange(0) / (dt > 0 ? dt : 1), gLinkIdle.exchange(0) / (dt > 0 ? dt : 1));
    // window visibility: display links are throttled for occluded windows (e.g. the game's fullscreen Space not on screen)
    dispatch_async(dispatch_get_main_queue(), ^{
        NSWindow *w = nil; for (NSWindow *x in NSApp.windows) if (x.isVisible && x.frame.size.width > 400) { w = x; break; }
        if (w) FLog("window: occluded %d, key %d, main %d, onActiveSpace %d, app active %d, screen %.0f Hz max",
                    (w.occlusionState & NSWindowOcclusionStateVisible) ? 0 : 1, w.isKeyWindow, w.isMainWindow, w.isOnActiveSpace, NSApp.isActive,
                    w.screen ? (double)w.screen.maximumFramesPerSecond : 0.0);
    });
    {
        char hp[160] = "", hu[160] = ""; int np = 0, nu = 0;
        for (int i = 0; i < 16; i++) { int a = gLagP[i].exchange(0), b = gLagU[i].exchange(0);
            if (a) np += snprintf(hp + np, sizeof(hp) - np, " %d:%d", i, a); if (b) nu += snprintf(hu + nu, sizeof(hu) - nu, " %d:%d", i, b); }
        FLog("frame lag (upscales ahead) at present:%s; at use:%s (usable <= %d)", hp, hu, kRing - 3);
    }
    static int k = 0; if (k++ % 6 == 0) FLog("drawable presents %d, frames without upscaler data %d, upscales %d (ignored %d) (over ~30 s)", gHolds.exchange(0), gDrops.exchange(0), gUpCalls.exchange(0), gUpIgnored.exchange(0));
    *real = dt > 0 ? (float)(r / dt) : 0; *gen = dt > 0 ? (float)(g / dt) : 0; *shown = dt > 0 ? (float)(s / dt) : 0;
}

static bool EnsureInterp(id<MTLDevice> dev, MTLPixelFormat cf, NSUInteger ow, NSUInteger oh) {
    if (gInterp && gIF == cf && gIDf == gDepth.pixelFormat && gIMf == gMotion.pixelFormat && gIW == gInW && gIH == gInH && gOW == ow && gOH == oh) return true;
    if (gInterpFailed && gIW == gInW && gOW == ow) return false;
    gInterp = nil; gInterpFailed = false;
    gIF = cf; gIDf = gDepth.pixelFormat; gIMf = gMotion.pixelFormat; gIW = gInW; gIH = gInH; gOW = ow; gOH = oh;
    if (@available(macOS 26.0, *)) {
        if (![MTLFXFrameInterpolatorDescriptor supportsDevice:dev]) { FLog("frame interpolation not supported on this GPU"); gInterpFailed = true; return false; }
        MTLFXFrameInterpolatorDescriptor *d = [MTLFXFrameInterpolatorDescriptor new];
        d.colorTextureFormat = cf; d.outputTextureFormat = cf;
        d.depthTextureFormat = gIDf; d.motionTextureFormat = gIMf;
        d.inputWidth = gInW; d.inputHeight = gInH; d.outputWidth = ow; d.outputHeight = oh;
        gInterp = [d newFrameInterpolatorWithDevice:dev];
        if (!gInterp) {
            FLog("interpolator creation FAILED c=%lu d=%lu m=%lu in %ux%u out %lux%lu", (unsigned long)cf, (unsigned long)gIDf,
                 (unsigned long)gIMf, gInW, gInH, (unsigned long)ow, (unsigned long)oh);
            gInterpFailed = true; return false;
        }
        id<MTLFXFrameInterpolator> fi = gInterp;
        FLog("interpolator %ux%u -> %lux%lu c=%lu d=%lu m=%lu usage c=%lu o=%lu d=%lu m=%lu", gInW, gInH, (unsigned long)ow, (unsigned long)oh,
             (unsigned long)cf, (unsigned long)gIDf, (unsigned long)gIMf, (unsigned long)fi.colorTextureUsage, (unsigned long)fi.outputTextureUsage,
             (unsigned long)fi.depthTextureUsage, (unsigned long)fi.motionTextureUsage);
        gHavePrev = false;
        return true;
    }
    gInterpFailed = true; return false;
}

static void Blit(id<MTLCommandBuffer> cb, id<MTLTexture> src, id<MTLTexture> dst) {
    id<MTLBlitCommandEncoder> b = [cb blitCommandEncoder];
    [b copyFromTexture:src sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:MTLSizeMake(src.width, src.height, 1)
             toTexture:dst destinationSlice:0 destinationLevel:0 destinationOrigin:MTLOriginMake(0, 0, 0)];
    [b endEncoding];
}

// Bilinear downscale of the drawable into the frame-generation resolution (one full-screen triangle).
static bool Downscale(id<MTLCommandBuffer> cb, id<MTLTexture> src, id<MTLTexture> dst) {
    if (!gDown) {
        id<MTLDevice> dev = cb.device; NSError *err = nil;
        NSString *src = @"#include <metal_stdlib>\nusing namespace metal;\n"
            "struct V { float4 p [[position]]; float2 uv; };\n"
            "vertex V cs2fg_vs(uint id [[vertex_id]]) { float2 uv = float2((id << 1) & 2, id & 2); V o; o.p = float4(uv.x * 2 - 1, 1 - uv.y * 2, 0, 1); o.uv = uv; return o; }\n"
            "fragment float4 cs2fg_fs(V i [[stage_in]], texture2d<float> t [[texture(0)]], sampler s [[sampler(0)]]) { return t.sample(s, i.uv); }\n";
        id<MTLLibrary> lib = [dev newLibraryWithSource:src options:nil error:&err];
        if (!lib) { FLog("downscale shader: %s", err.localizedDescription.UTF8String); return false; }
        MTLRenderPipelineDescriptor *pd = [MTLRenderPipelineDescriptor new];
        pd.vertexFunction = [lib newFunctionWithName:@"cs2fg_vs"]; pd.fragmentFunction = [lib newFunctionWithName:@"cs2fg_fs"];
        pd.colorAttachments[0].pixelFormat = dst.pixelFormat;
        gDown = [dev newRenderPipelineStateWithDescriptor:pd error:&err];
        if (!gDown) { FLog("downscale pipeline: %s", err.localizedDescription.UTF8String); return false; }
        MTLSamplerDescriptor *sd = [MTLSamplerDescriptor new]; sd.minFilter = MTLSamplerMinMagFilterLinear; sd.magFilter = MTLSamplerMinMagFilterLinear;
        gLinear = [dev newSamplerStateWithDescriptor:sd];
    }
    MTLRenderPassDescriptor *rp = [MTLRenderPassDescriptor renderPassDescriptor];
    rp.colorAttachments[0].texture = dst; rp.colorAttachments[0].loadAction = MTLLoadActionDontCare; rp.colorAttachments[0].storeAction = MTLStoreActionStore;
    id<MTLRenderCommandEncoder> e = [cb renderCommandEncoderWithDescriptor:rp];
    [e setRenderPipelineState:gDown]; [e setFragmentTexture:src atIndex:0]; [e setFragmentSamplerState:gLinear atIndex:0];
    [e drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:3];
    [e endEncoding];
    return true;
}

// Upscale to the panel's native size: Catmull-Rom (bicubic, 9 bilinear taps) then contrast-adaptive sharpening (AMD CAS idea:
// sharpen less where local contrast is already high, so edges do not ring). CS2_FG_SHARPEN=0..1 (default 0.5).
static id<MTLRenderPipelineState> gUp;
static bool Upscale(id<MTLCommandBuffer> cb, id<MTLTexture> src, id<MTLTexture> dst) {
    if (!gUp) {
        static bool failed = false; if (failed) return false;
        id<MTLDevice> dev = cb.device; NSError *err = nil;
        NSString *code = @"#include <metal_stdlib>\nusing namespace metal;\n"
            "struct V { float4 p [[position]]; float2 uv; };\n"
            "vertex V up_vs(uint id [[vertex_id]]) { float2 uv = float2((id << 1) & 2, id & 2); V o; o.p = float4(uv.x * 2 - 1, 1 - uv.y * 2, 0, 1); o.uv = uv; return o; }\n"
            "static float3 cr(texture2d<float> t, sampler s, float2 uv, float2 ts) {\n"
            "  float2 sp = uv / ts; float2 c = floor(sp - 0.5) + 0.5; float2 f = sp - c;\n"
            "  float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f)), w1 = 1.0 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2.0 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);\n"
            "  float2 w12 = w1 + w2, o12 = w2 / w12; float2 p0 = (c - 1) * ts, p3 = (c + 2) * ts, p12 = (c + o12) * ts;\n"
            "  float3 r = 0;\n"
            "  r += t.sample(s, float2(p0.x, p0.y)).rgb * w0.x * w0.y;  r += t.sample(s, float2(p12.x, p0.y)).rgb * w12.x * w0.y;  r += t.sample(s, float2(p3.x, p0.y)).rgb * w3.x * w0.y;\n"
            "  r += t.sample(s, float2(p0.x, p12.y)).rgb * w0.x * w12.y; r += t.sample(s, float2(p12.x, p12.y)).rgb * w12.x * w12.y; r += t.sample(s, float2(p3.x, p12.y)).rgb * w3.x * w12.y;\n"
            "  r += t.sample(s, float2(p0.x, p3.y)).rgb * w0.x * w3.y;  r += t.sample(s, float2(p12.x, p3.y)).rgb * w12.x * w3.y;  r += t.sample(s, float2(p3.x, p3.y)).rgb * w3.x * w3.y;\n"
            "  return max(r, 0.0); }\n"
            "fragment float4 up_fs(V i [[stage_in]], texture2d<float> t [[texture(0)]], sampler s [[sampler(0)]], constant float &amt [[buffer(0)]]) {\n"
            "  float2 ts = 1.0 / float2(t.get_width(), t.get_height());\n"
            "  float3 c = cr(t, s, i.uv, ts);\n"
            "  if (amt <= 0.0) return float4(c, 1);\n"
            "  float3 n = t.sample(s, i.uv + float2(0, -ts.y)).rgb, so = t.sample(s, i.uv + float2(0, ts.y)).rgb, w = t.sample(s, i.uv + float2(-ts.x, 0)).rgb, e = t.sample(s, i.uv + float2(ts.x, 0)).rgb;\n"
            "  float3 mn = min(c, min(min(n, so), min(w, e))), mx = max(c, max(max(n, so), max(w, e)));\n"
            "  float3 k = sqrt(saturate(min(mn, 1.0 - mx) / max(mx, 1e-4))) * (-1.0 / mix(8.0, 5.0, amt));\n"
            "  return float4(saturate((c + (n + so + w + e) * k) / (1.0 + 4.0 * k)), 1); }\n";
        id<MTLLibrary> lib = [dev newLibraryWithSource:code options:nil error:&err];
        if (!lib) { FLog("upscale shader: %s", err.localizedDescription.UTF8String); failed = true; return false; }
        MTLRenderPipelineDescriptor *pd = [MTLRenderPipelineDescriptor new];
        pd.vertexFunction = [lib newFunctionWithName:@"up_vs"]; pd.fragmentFunction = [lib newFunctionWithName:@"up_fs"];
        pd.colorAttachments[0].pixelFormat = dst.pixelFormat;
        gUp = [dev newRenderPipelineStateWithDescriptor:pd error:&err];
        if (!gUp) { FLog("upscale pipeline: %s", err.localizedDescription.UTF8String); failed = true; return false; }
        if (!gLinear) { MTLSamplerDescriptor *sd = [MTLSamplerDescriptor new]; sd.minFilter = MTLSamplerMinMagFilterLinear; sd.magFilter = MTLSamplerMinMagFilterLinear; gLinear = [dev newSamplerStateWithDescriptor:sd]; }
        FLog("presenter upscale: Catmull-Rom + contrast-adaptive sharpening");
    }
    static float amt = getenv("CS2_FG_SHARPEN") ? (float)atof(getenv("CS2_FG_SHARPEN")) : 0.5f;
    MTLRenderPassDescriptor *rp = [MTLRenderPassDescriptor renderPassDescriptor];
    rp.colorAttachments[0].texture = dst; rp.colorAttachments[0].loadAction = MTLLoadActionDontCare; rp.colorAttachments[0].storeAction = MTLStoreActionStore;
    id<MTLRenderCommandEncoder> e = [cb renderCommandEncoderWithDescriptor:rp];
    [e setRenderPipelineState:gUp]; [e setFragmentTexture:src atIndex:0]; [e setFragmentSamplerState:gLinear atIndex:0];
    [e setFragmentBytes:&amt length:sizeof(amt) atIndex:0];
    [e drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:3];
    [e endEncoding];
    return true;
}

// Some screens never report when a frame reached them: on a virtual display (CGVirtualDisplay, e.g. a 4K HiDPI screen
// mirrored to a 1080p panel) every drawable comes back with presentedTime 0 although it is shown (prestest 2026-12-13:
// virtual "CS2 4K" 0 of 217, built-in 423 of 431, same program). With the window visible and 120 such presents in a row,
// presents are counted instead (the guard and the HUD would otherwise see 0 shown and turn frame generation off). The
// first real present time switches back. Occluded windows keep counting 0 (nothing reaches the screen there).
static std::atomic<bool> gWinVisible{false}, gNoTimes{false};
static std::atomic<int> gZeroRun{0};
static double gWinPollT = 0;
static void PollWindow() {
    double now = CACurrentMediaTime();
    if (now - gWinPollT < 0.5) return;
    gWinPollT = now;
    dispatch_async(dispatch_get_main_queue(), ^{
        NSWindow *w = nil; for (NSWindow *x in NSApp.windows) if (x.isVisible && x.frame.size.width > 400) { w = x; break; }
        gWinVisible = w && (w.occlusionState & NSWindowOcclusionStateVisible);
    });
}
static void CountShown(id<MTLDrawable> d) {
    [d addPresentedHandler:^(id<MTLDrawable> dd) {
        if (dd.presentedTime > 0) {
            gZeroRun = 0;
            if (gNoTimes.exchange(false)) FLog("screen reports present times again");
            gShown++; gTotShown++;
            return;
        }
        int z = ++gZeroRun;
        if (z >= 120 && gWinVisible && !gNoTimes.exchange(true)) FLog("screen reports no present times (virtual display?): counting presented frames");
        if (gNoTimes && gWinVisible) { gShown++; gTotShown++; }
    }];
}

// Generated and real frames go to our own CAMetalLayer, a sublayer covering Unity's layer (the UI WebView stays above both),
// so Unity keeps all of its drawables; its own drawable is still presented underneath (hidden).
static CAMetalLayer *gOverlay = nil;
static bool gOverlayPending = false;
static bool OverlayReady(CAMetalLayer *ul, CGSize ds) {
    if (gOverlay && CGSizeEqualToSize(gOverlay.drawableSize, ds) && gOverlay.pixelFormat == ul.pixelFormat && !gOverlay.hidden) return true;
    if (gOverlayPending) return false;
    gOverlayPending = true;
    dispatch_async(dispatch_get_main_queue(), ^{
        [CATransaction begin]; [CATransaction setDisableActions:YES];
        ul.framebufferOnly = NO;
        static int want = getenv("CS2_FG_UNITYDRAWABLES") ? atoi(getenv("CS2_FG_UNITYDRAWABLES")) : 3;
        if (ul.maximumDrawableCount != (NSUInteger)want) {
            FLog("Unity layer: maximumDrawableCount %lu -> %d, displaySync %d", (unsigned long)ul.maximumDrawableCount, want, (int)ul.displaySyncEnabled);
            ul.maximumDrawableCount = want;
        }
        if (!gOverlay) {
            gOverlay = [CAMetalLayer layer];
            gOverlay.device = ul.device; gOverlay.opaque = YES; gOverlay.framebufferOnly = NO;
            gOverlay.maximumDrawableCount = 3;
            gOverlay.colorspace = ul.colorspace;
            // index 0: above Unity's own content, below the UI (the WebView's layer is a sibling sublayer; addSublayer put
            // the overlay on top of it and hid the HUD/menus whenever frame generation was presenting)
            [ul insertSublayer:gOverlay atIndex:0];
            FLog("overlay layer added (%.0fx%.0f px)", ds.width, ds.height);
        }
        gOverlay.pixelFormat = ul.pixelFormat;
        gOverlay.contentsScale = ul.contentsScale;
        gOverlay.frame = ul.bounds;
        if (ul.sublayers.firstObject != gOverlay) { [gOverlay removeFromSuperlayer]; [ul insertSublayer:gOverlay atIndex:0]; }
        {   // log the stacking once per change: the UI WebView must be above the overlay
            NSMutableString *st = [NSMutableString new]; CALayer *root = ul.superlayer ?: ul;
            for (CALayer *l in ul.sublayers) [st appendFormat:@" %s%s", class_getName([l class]), l == gOverlay ? "(overlay)" : ""];
            static NSString *lastSt = nil; if (![st isEqualToString:lastSt ?: @""]) { lastSt = [st copy]; FLog("Unity layer sublayers (bottom->top):%s; superlayer %s with %lu sublayers", st.UTF8String, class_getName([root class]), (unsigned long)root.sublayers.count); }
        }
        gOverlay.drawableSize = ds;
        gOverlay.hidden = NO;
        [CATransaction commit];
        gOverlayPending = false;
    });
    return false;
}
static void HideOverlay() {
    dispatch_async(dispatch_get_main_queue(), ^{ if (gOverlay) { [CATransaction begin]; [CATransaction setDisableActions:YES]; gOverlay.hidden = YES; [CATransaction commit]; } });
}

static IMP oPresent, oPresentAt, oPresentAfter, oCommit;
static const void *kOurs = &kOurs;
static int gPace = -1;
static void RawPresent(id<MTLCommandBuffer> cb, id d);
static void RawPresentAfter(id<MTLCommandBuffer> cb, id d, CFTimeInterval t) {
    if (gPace < 0) gPace = getenv("CS2_FG_NOPACE") ? 0 : 1;
    if (!gPace) { RawPresent(cb, d); return; }
    objc_setAssociatedObject(d, kOurs, @YES, OBJC_ASSOCIATION_RETAIN_NONATOMIC);
    ((void (*)(id, SEL, id, CFTimeInterval))oPresentAfter)(cb, @selector(presentDrawable:afterMinimumDuration:), d, t);
}
static void RawPresent(id<MTLCommandBuffer> cb, id d) {
    objc_setAssociatedObject(d, kOurs, @YES, OBJC_ASSOCIATION_RETAIN_NONATOMIC);
    ((void (*)(id, SEL, id))oPresent)(cb, @selector(presentDrawable:), d);
}

// ---- presenter: frames are rendered into our own texture ring; a CAMetalDisplayLink on its own thread shows the next queued
// frame at the display's refresh, half a rendered-frame interval after the previous one (never blocks the producer) ----
struct PFrame { id<MTLTexture> tex; bool gen; double t; uint64_t ready; };
static std::mutex &gPMu = *new std::mutex;  // never destroyed (see gMu)
static PFrame gPQ[8]; static int gPHead = 0, gPCount = 0;
static id<MTLTexture> gPRing[6]; static int gPRingNext = 0;
static double gLastShow = 0;
static id gLink = nil;  // CAMetalDisplayLink
// Display-link watchdog: if the link stops calling back (seen in the main menu: 116 -> 0 calls/s while Unity kept
// rendering -> black screen), Unity's own frames are shown and the link is rebuilt a second later. 1.5 s, not 0.3: with the
// GPU busy (a city at 40+ ms per frame) the overlay's drawables come back slowly and the link runs at 15-40 calls/s with
// gaps of 0.3 s; treating those as stalls hid the overlay ~once a second and dropped every generated frame (2026-12-13).
static std::atomic<double> gLastLinkT{0}; static double gStallUntil = 0; static int gStalls = 0;
static id<MTLTexture> NextRingTex(id<MTLDevice> dev, MTLPixelFormat f, NSUInteger w, NSUInteger h) {
    int i = gPRingNext; gPRingNext = (gPRingNext + 1) % 6;
    gPRing[i] = Ensure(gPRing[i], dev, f, w, h, MTLTextureUsageShaderRead | MTLTextureUsageShaderWrite | MTLTextureUsageRenderTarget);
    return gPRing[i];
}
static void PushFrame(id<MTLTexture> t, bool gen, uint64_t ready) {
    std::lock_guard<std::mutex> lk(gPMu);
    if (gPCount >= 6) { gPHead = (gPHead + 1) % 8; gPCount--; gPDropped++; }  // presenter far behind: drop the oldest
    gPQ[(gPHead + gPCount) % 8] = {t, gen, CACurrentMediaTime(), ready}; gPCount++;
}
@interface CS2FGLinkDelegate : NSObject <CAMetalDisplayLinkDelegate>
@end
@implementation CS2FGLinkDelegate
- (void)metalDisplayLink:(CAMetalDisplayLink *)link needsUpdate:(CAMetalDisplayLinkUpdate *)update API_AVAILABLE(macos(14.0)) {
    double now = CACurrentMediaTime();
    gLinkCalls++; gLastLinkT = now;
    PFrame f{}; bool have = false;
    {
        std::lock_guard<std::mutex> lk(gPMu);
        // due when half a rendered-frame interval passed since the last shown frame (one refresh early is fine); show at once
        // when frames pile up
        double due = gLastShow + gInterval * 0.5 - 0.0045;  // half a 120 Hz refresh early is fine
        // only frames whose generation command buffer has finished (no GPU wait while holding the display's drawable)
        uint64_t done = gProdEvent ? gProdEvent.signaledValue : 0;
        while (gPCount > 4 && gPQ[(gPHead + 1) % 8].ready <= done) { gPHead = (gPHead + 1) % 8; gPCount--; gPDropped++; }
        if (gPCount > 0 && gPQ[gPHead].ready <= done && (now >= due || gPCount >= 3)) { f = gPQ[gPHead]; gPHead = (gPHead + 1) % 8; gPCount--; have = true; }
    }
    if (!have || !gPresQueue) { gLinkIdle++; return; }
    id<CAMetalDrawable> d = update.drawable;
    if (!d) return;
    id<MTLCommandBuffer> cb = [gPresQueue commandBuffer]; cb.label = @"cs2-fg";
    // a drawable taken from the link must always be presented: dropping them (size changes while the menu loads) made the
    // link stop calling back (black screen). Different sizes are scaled.
    if (!d.texture.isFramebufferOnly && d.texture.width == f.tex.width && d.texture.height == f.tex.height) Blit(cb, f.tex, d.texture);
    else if (!Upscale(cb, f.tex, d.texture)) Downscale(cb, f.tex, d.texture);
    CountShown(d);
    RawPresent(cb, d);
    [cb commit];
    gLastShow = now;
}
@end
// gLink is only set on the presenter thread: without this flag every frame until then started another link (43 links
// fighting over the layer's drawables -> ~5 fps shown, 2026-12-13)
static std::atomic<bool> gLinkStarting{false};
static void StartLink(CAMetalLayer *layer) {
    if (gLink || gLinkStarting.exchange(true)) return;
    if (@available(macOS 14.0, *)) {
        static CS2FGLinkDelegate *del = [CS2FGLinkDelegate new];
        NSThread *th = [[NSThread alloc] initWithBlock:^{
            CAMetalDisplayLink *l = [[CAMetalDisplayLink alloc] initWithMetalLayer:layer];
            l.delegate = del;
            l.preferredFrameRateRange = CAFrameRateRangeMake(60, 120, 120);
            static float lat = getenv("CS2_FG_LATENCY") ? (float)atof(getenv("CS2_FG_LATENCY")) : 1.f;
            l.preferredFrameLatency = lat;  // 1 = as verified on Dec 12 (119 callbacks/s); CS2_FG_LATENCY to test others
            gLink = l; gLinkStarting = false;
            [l addToRunLoop:[NSRunLoop currentRunLoop] forMode:NSDefaultRunLoopMode];
            FLog("display link presenter started");
            [[NSRunLoop currentRunLoop] run];
        }];
        th.name = @"cs2-fg presenter"; th.qualityOfService = NSQualityOfServiceUserInteractive;
        [th start];
    }
}

// Runs on our serial queue for each frame Unity presents.
// Diagnostic (CS2_FG_DUMP=<dir>): every 10 s write the presenter's real and generated frame as raw pixels
// (<dir>/fgdump-<n>-<real|gen>-<w>x<h>-f<fmt>.raw).
static void DumpTex(id<MTLCommandBuffer> cb, id<MTLTexture> t, const char *kind, int n) {
    const char *dir = getenv("CS2_FG_DUMP"); if (!dir || !t) return;
    NSUInteger bpp = t.pixelFormat == MTLPixelFormatRGBA16Float ? 8 : 4, row = t.width * bpp;
    id<MTLBuffer> buf = [cb.device newBufferWithLength:row * t.height options:MTLResourceStorageModeShared];
    id<MTLBlitCommandEncoder> b = [cb blitCommandEncoder];
    [b copyFromTexture:t sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:MTLSizeMake(t.width, t.height, 1)
              toBuffer:buf destinationOffset:0 destinationBytesPerRow:row destinationBytesPerImage:row * t.height];
    [b endEncoding];
    std::string path = std::string(dir) + "/fgdump-" + std::to_string(n) + "-" + kind + "-" + std::to_string(t.width) + "x" + std::to_string(t.height) + "-f" + std::to_string((int)t.pixelFormat) + ".raw";
    [cb addCompletedHandler:^(id<MTLCommandBuffer>) { FILE *f = fopen(path.c_str(), "wb"); if (f) { fwrite(buf.contents, 1, buf.length, f); fclose(f); } }];
}
// Direct presentation (opt-in, CS2_FG_DIRECT=1): the generation command buffer itself presents the generated frame and then
// the real one at least half a rendered interval later (presentDrawable:afterMinimumDuration:). Written 2026-12-13 when the
// display link ran at 15-46 callbacks/s; that turned out to be the unattended machine (the Dec 12 binaries failed the same
// way, run ctl-1), so the link presenter that showed 2x rendered on Dec 12 stays the default. Not verified on screen.
static bool DirectMode() { static int d = -1; if (d < 0) d = getenv("CS2_FG_DIRECT") ? 1 : 0; return d == 1; }
static bool ShowDirect(id<MTLCommandBuffer> cb, id<MTLTexture> src, double after) {
    if (!gOverlay || gOverlay.hidden) return false;
    id<CAMetalDrawable> d = [gOverlay nextDrawable];  // waits for a free drawable: back-pressure on the generation queue only
    if (!d) return false;
    if (!d.texture.isFramebufferOnly && d.texture.width == src.width && d.texture.height == src.height) Blit(cb, src, d.texture);
    else if (!Upscale(cb, src, d.texture)) Downscale(cb, src, d.texture);
    CountShown(d);
    if (after > 0) RawPresentAfter(cb, d, after); else RawPresent(cb, d);
    return true;
}
static void PresentWithGenerated(id<MTLCommandQueue> q, id<CAMetalDrawable> drawable, long frame, uint64_t waitFor) {
    double now = CACurrentMediaTime();
    if (gLastCommit > 0) { double dt = now - gLastCommit; if (dt > 0 && dt < 0.5) gInterval = gInterval * 0.8 + dt * 0.2; }
    PollWindow();
    gLastCommit = now;
    gReal++; gTotReal++;
    id<MTLCommandBuffer> cb;
    if (gFgQueue && gEvent && waitFor) { cb = [gFgQueue commandBuffer]; [cb encodeWaitForEvent:gEvent value:waitFor]; }
    else cb = [q commandBuffer];
    cb.label = @"cs2-fg";
    id<MTLTexture> dt = drawable.texture;
    id keep = drawable;
    [cb addCompletedHandler:^(id<MTLCommandBuffer>) { (void)keep; }];  // Unity's drawable stays ours until the copy ran
    double half = gInterval * 0.5;
    CAMetalLayer *ul = drawable.layer;
    NSUInteger tw = dt.width, th = dt.height;
    if (gScreenW && gScreenH && gScreenW < tw && gScreenH < th) { tw = gScreenW; th = gScreenH; }
    if (const char *v = getenv("CS2_FG_SCALE")) { float f = (float)atof(v); if (f > 0.2f && f < 1.f) { tw = (NSUInteger)(dt.width * f); th = (NSUInteger)(dt.height * f); } }
    static bool noGen = getenv("CS2_FG_NOGEN") != nullptr;
    bool haveIn = false;
    {   // short: only the ring read is shared with the render thread (never hold it while waiting for a drawable)
        std::lock_guard<std::mutex> lk(gMu);
        // behind by more than one frame: the ring entry may be rewritten before this command buffer runs; show the real frame only
        if (frame >= 0) { long l = gUpSeq - frame; gLagU[l < 0 ? 0 : l > 15 ? 15 : l]++; }
        if (frame >= 0 && frame < gUpSeq && gUpSeq - frame <= kRing - 3) {
            FrameIn &f = gRing[frame % kRing];
            if (f.d && f.m && f.w) { gDepth = f.d; gMotion = f.m; gInW = f.w; gInH = f.h; gJx = f.jx; gJy = f.jy; gReset = gReset || f.reset; haveIn = true; }
        }
    }
    if (!haveIn) gDrops++;
    // the overlay presents at the panel's own pixel size: the frame is upscaled by the presenter (sharp filter) instead of macOS (bilinear)
    CGSize nat = CGSizeMake(ul.bounds.size.width * ul.contentsScale, ul.bounds.size.height * ul.contentsScale);
    static bool noSharp = getenv("CS2_FG_NOSHARP") != nullptr;
    if (noSharp || nat.width < tw || nat.height < th) nat = CGSizeMake(tw, th);
    bool ok = !dt.isFramebufferOnly && CACurrentMediaTime() > gStallUntil && OverlayReady(ul, nat);
    id<MTLTexture> genTex = nil, realTex = nil;
    if (ok) {
        if (!DirectMode()) StartLink(gOverlay);
        id<MTLDevice> dev = cb.device;
        MTLTextureUsage u = MTLTextureUsageShaderRead | MTLTextureUsageShaderWrite | MTLTextureUsageRenderTarget;
        gCur = Ensure(gCur, dev, dt.pixelFormat, tw, th, u);
        if (tw == dt.width && th == dt.height) Blit(cb, dt, gCur); else Downscale(cb, dt, gCur);
        static float gsEnv = getenv("CS2_FG_GENSCALE") ? (float)atof(getenv("CS2_FG_GENSCALE")) : 0.f;
        float gs = gsEnv > 0 ? gsEnv : gGenScale.load();
        NSUInteger gw = (gs > 0.2f && gs < 1.f) ? (NSUInteger)(tw * gs) : tw, gh = (gs > 0.2f && gs < 1.f) ? (NSUInteger)(th * gs) : th;
        bool small = gw != tw;
        if (small) { gCurS = Ensure(gCurS, dev, dt.pixelFormat, gw, gh, u); Downscale(cb, gCur, gCurS); }
        id<MTLTexture> cS = small ? gCurS : gCur, pS = small ? gPrevS : gPrev;
        if (!noGen && haveIn && gHavePrev && !gReset && pS && pS.width == cS.width && pS.height == cS.height && EnsureInterp(dev, dt.pixelFormat, gw, gh)) {
            if (@available(macOS 26.0, *)) {
                id<MTLFXFrameInterpolator> fi = gInterp;
                fi.colorTexture = cS; fi.prevColorTexture = pS; gPrevForDump = pS;
                fi.depthTexture = gDepth; fi.motionTexture = gMotion;
                float mx = gMvMode == 1 ? (float)gInW : (float)gw, my = gMvMode == 1 ? (float)gInH : (float)gh;
                fi.motionVectorScaleX = -mx * gMvMul; fi.motionVectorScaleY = -my * gMvMul * gMvMulY;
                fi.deltaTime = (float)gInterval;
                fi.nearPlane = gNear; fi.farPlane = gFar; fi.fieldOfView = gFov; fi.aspectRatio = gAspect;
                fi.jitterOffsetX = gJx; fi.jitterOffsetY = gJy;
                fi.depthReversed = YES;
                fi.shouldResetHistory = NO;
                id<MTLTexture> gt = NextRingTex(dev, dt.pixelFormat, tw, th);
                static bool fake = getenv("CS2_FG_FAKEGEN") != nullptr;  // diagnostic: duplicate the real frame instead
                if (fake) Blit(cb, gCur, gt);
                else if (small) {
                    gGenS = Ensure(gGenS, dev, dt.pixelFormat, gw, gh, u | fi.outputTextureUsage);
                    fi.outputTexture = gGenS; [fi encodeToCommandBuffer:cb];
                    Downscale(cb, gGenS, gt);  // bilinear up to the output size
                }
                else { fi.outputTexture = gt; [fi encodeToCommandBuffer:cb]; }
                genTex = gt;
            }
        }
        realTex = NextRingTex(dev, dt.pixelFormat, tw, th);
        Blit(cb, gCur, realTex);
        std::swap(gPrev, gCur); std::swap(gPrevS, gCurS); gHavePrev = true; gReset = false;
    } else {
        gHavePrev = false;
    }
    if (getenv("CS2_FG_DUMP") && genTex && realTex) {
        static double nextDump = 0; static int nd = 0;
        // CS2_FG_MVSWEEP="mode:mulX:mulY,...": dump, then switch to the next motion-vector convention (dump name carries it)
        static std::vector<std::string> sweep; static size_t si = 0; static bool parsed = false;
        if (!parsed) { parsed = true; if (const char *v = getenv("CS2_FG_MVSWEEP")) { std::string t(v); size_t p0 = 0; while (p0 <= t.size()) { size_t c = t.find(',', p0); if (c == std::string::npos) c = t.size(); sweep.push_back(t.substr(p0, c - p0)); p0 = c + 1; } } }
        if (now > nextDump) {
            nextDump = now + (sweep.empty() ? 10 : 4);
            std::string tag = sweep.empty() ? "" : "_" + sweep[(si + sweep.size() - 1) % sweep.size()];
            if (nd > 0 || sweep.empty()) { DumpTex(cb, genTex, ("gen" + tag).c_str(), nd); DumpTex(cb, realTex, ("real" + tag).c_str(), nd); if (gPrevForDump) DumpTex(cb, gPrevForDump, ("prev" + tag).c_str(), nd); }
            nd++;
            if (!sweep.empty()) { int m = 0; float x = 1, y = 1; sscanf(sweep[si % sweep.size()].c_str(), "%d:%f:%f", &m, &x, &y); gMvMode = m; gMvMul = x; gMvMulY = y; si++; FLog("mv sweep -> mode %d mulX %.2f mulY %.2f", m, x, y); }
        }
    }
    if (DirectMode()) {
        bool shownGen = genTex && ShowDirect(cb, genTex, 0);
        if (realTex) ShowDirect(cb, realTex, shownGen ? half : 0);
        [cb commit];
        if (genTex) gGen++;
        return;
    }
    uint64_t ready = 0;
    if ((genTex || realTex) && gProdEvent) { ready = ++gProdSeq; [cb encodeSignalEvent:gProdEvent value:ready]; }
    [cb commit];
    if (genTex) { PushFrame(genTex, true, ready); gGen++; }
    if (realTex) PushFrame(realTex, false, ready);
}

// --- hooks on Unity's command buffer class ---
static const void *kHeld = &kHeld;
static bool Hold(id self, id drawable) {
    if (!Enabled() || ![drawable conformsToProtocol:@protocol(CAMetalDrawable)] || objc_getAssociatedObject(drawable, kOurs)) return false;
    static bool once = false; if (!once) { once = true; FLog("holding Unity's present (drawable %s)", class_getName([drawable class])); }
    objc_setAssociatedObject(self, kHeld, drawable, OBJC_ASSOCIATION_RETAIN_NONATOMIC);
    return true;
}
static void hPresent(id self, SEL s, id d) { Hold(self, d); ((void (*)(id, SEL, id))oPresent)(self, s, d); }
static void hPresentAt(id self, SEL s, id d, CFTimeInterval t) { Hold(self, d); ((void (*)(id, SEL, id, CFTimeInterval))oPresentAt)(self, s, d, t); }
static void hPresentAfter(id self, SEL s, id d, CFTimeInterval t) { Hold(self, d); ((void (*)(id, SEL, id, CFTimeInterval))oPresentAfter)(self, s, d, t); }
static const void *kSigVal = &kSigVal;
static thread_local uint64_t tCurSig = 0;  // signal value of the command buffer whose scheduled handler is running
static IMP oAddSched;
static const void *kWantSig = &kWantSig;
static void hAddSched(id self, SEL s, MTLCommandBufferHandler block) {
    if (!Enabled()) { ((void (*)(id, SEL, MTLCommandBufferHandler))oAddSched)(self, s, block); return; }
    objc_setAssociatedObject(self, kWantSig, @YES, OBJC_ASSOCIATION_RETAIN_NONATOMIC);  // only these get an event signal
    MTLCommandBufferHandler wrapped = ^(id<MTLCommandBuffer> b) {
        NSNumber *v = objc_getAssociatedObject(b, kSigVal);
        tCurSig = v ? v.unsignedLongLongValue : 0;
        block(b);
        tCurSig = 0;
    };
    ((void (*)(id, SEL, MTLCommandBufferHandler))oAddSched)(self, s, wrapped);
}
static void hCommit(id self, SEL s) {
    if (gEvent && gQueue && Enabled()) {
        id<MTLCommandBuffer> cb = self;
        if (objc_getAssociatedObject(cb, kWantSig) && cb.commandQueue == gQueue && ![cb.label isEqualToString:@"cs2-fg"]) {
            uint64_t v = ++gSig;
            [cb encodeSignalEvent:gEvent value:v];
            objc_setAssociatedObject(cb, kSigVal, @(v), OBJC_ASSOCIATION_RETAIN_NONATOMIC);
        }
    }
    id held = objc_getAssociatedObject(self, kHeld);
    ((void (*)(id, SEL))oCommit)(self, s);
    if (held) {
        objc_setAssociatedObject(self, kHeld, nil, OBJC_ASSOCIATION_RETAIN_NONATOMIC);
        @autoreleasepool { PresentWithGenerated([(id<MTLCommandBuffer>)self commandQueue], held, -1, 0); }
    }
}
static IMP oDrawPresent;
// [drawable present] (Unity calls it from its command buffer's scheduled handler): hand the drawable to our serial queue.
static void hDrawPresent(id self, SEL s) {
    gHolds++;
    if (!Enabled() || !gQueue || objc_getAssociatedObject(self, kOurs)) { ((void (*)(id, SEL))oDrawPresent)(self, s); return; }
    static bool once = false; if (!once) { once = true; FLog("holding Unity's [drawable present]"); }
    long up = gUpSeq.load(), fr = gPresSeq.load();
    { long l = up - fr; gLagP[l < 0 ? 0 : l > 15 ? 15 : l]++; }
    if (fr >= up || up - fr > kRing - 1) fr = up - 1;  // resync (frames without an upscale, or a burst)
    gPresSeq = fr + 1;
    id<MTLCommandQueue> q = gQueue; id d = self;
    uint64_t waitFor = tCurSig ? tCurSig : gSig.load();  // the command buffer that rendered this frame, if known
    if (tCurSig) gExact++;
    // Unity's own frame would only be composited underneath the overlay; once the overlay shows, it is dropped (released
    // unpresented, so Unity's drawables never wait for us). CS2_FG_PRESENTUNITY=1 presents it anyway.
    {
        double now = CACurrentMediaTime();
        if (gLink && gOverlay && !gOverlay.hidden && gLastLinkT.load() > 0 && now - gLastLinkT.load() > 1.5 && now > gStallUntil) {
            gStallUntil = now + 1.0; gStalls++;
            FLog("display link stalled (%.2f s without a callback): showing Unity's frames, rebuilding the link (stall %d)", now - gLastLinkT.load(), gStalls);
            id old = gLink; gLink = nil; gLastLinkT = 0;
            dispatch_async(dispatch_get_main_queue(), ^{ if (@available(macOS 14.0, *)) [(CAMetalDisplayLink *)old invalidate]; });
            HideOverlay();
        }
    }
    static bool presentUnity = getenv("CS2_FG_PRESENTUNITY") != nullptr;
    if (presentUnity || !gOverlay || gOverlay.hidden) ((void (*)(id, SEL))oDrawPresent)(self, s);
    dispatch_async(gWork, ^{ @autoreleasepool { PresentWithGenerated(q, d, fr, waitFor); } });
}
static void Swz(Class c, SEL s, IMP imp, IMP *orig) {
    Method m = class_getInstanceMethod(c, s); if (!m) { FLog("no method %s", sel_getName(s)); return; }
    *orig = method_setImplementation(m, imp);
}

__attribute__((constructor)) static void InstallFG() {
    if (const char *v = getenv("CS2_FG_MVMUL")) gMvMul = (float)atof(v);
    if (const char *v = getenv("CS2_FG_MVMODE")) gMvMode = atoi(v);
    if (getenv("CS2_FG_OFF")) return;  // hard off: no hooks at all
    id<MTLDevice> dev = MTLCreateSystemDefaultDevice();
    id<MTLCommandBuffer> cb = [[dev newCommandQueue] commandBuffer];
    Class c = [cb class];
    Swz(c, @selector(presentDrawable:), (IMP)hPresent, &oPresent);
    Swz(c, @selector(presentDrawable:atTime:), (IMP)hPresentAt, &oPresentAt);
    Swz(c, @selector(presentDrawable:afterMinimumDuration:), (IMP)hPresentAfter, &oPresentAfter);
    Swz(c, @selector(commit), (IMP)hCommit, &oCommit);
    Swz(c, @selector(addScheduledHandler:), (IMP)hAddSched, &oAddSched);
    gWork = dispatch_queue_create("cs2-fg", DISPATCH_QUEUE_SERIAL);
    if (Class dc = NSClassFromString(@"CAMetalDrawable")) Swz(dc, @selector(present), (IMP)hDrawPresent, &oDrawPresent);
    gSwizzled = true;
    FLog("present hooks on %s (enabled=%d)", class_getName(c), Enabled() ? 1 : 0);
}
