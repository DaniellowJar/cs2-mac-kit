// Mac backend for Unity's NVIDIA module (UnityEngine.NVIDIAModule -> DllImport "NVUnityPlugin").
// HDRP's DLSS pass (temporal upscaler slot: jittered low-res colour + depth + motion -> full-res output) drives this
// library; the upscaling itself is Apple MetalFX's temporal scaler. The game's own "DLSS" quality setting selects
// the render scale (see kScale below). Build: ./build.sh  Install: Contents/Plugins/libNVUnityPlugin.dylib
#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#import <MetalFX/MetalFX.h>
#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsMetal.h"

#include <atomic>
#include <dlfcn.h>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <unordered_map>

// Layouts must match UnityEngine.NVIDIAModule (sequential C# structs).
struct InitData { uint32_t inW, inH, outW, outH; int32_t quality; int32_t flags; uint32_t slot; };
struct ExecData {
    int32_t reset; float sharpness, mvScaleX, mvScaleY, jitterX, jitterY, preExposure;
    uint32_t subX, subY, subW, subH, invX, invY, slot;
};
struct Optimal { uint32_t outW, outH; float sharpness; uint32_t maxW, maxH, minW, minH; };

enum { kTexColorIn = 0, kTexColorOut, kTexDepth, kTexMotion, kTexTransparency, kTexExposure, kTexBias, kTexCount };
static const int kBaseEvent = 0x4D4658;  // "MFX"
enum { kEvDestroy = 0, kEvExecute = 1, kEvInit = 2 };

struct Slot {
    InitData init{};
    void *tex[kTexCount]{};
    id<MTLFXTemporalScaler> scaler = nil;
    id<MTLTexture> ownOut = nil;  // used when Unity's output texture lacks the usage MetalFX needs
    MTLPixelFormat cf = MTLPixelFormatInvalid, df = MTLPixelFormatInvalid, mf = MTLPixelFormatInvalid, of = MTLPixelFormatInvalid;
    NSUInteger iw = 0, ih = 0, ow = 0, oh = 0;
    bool failed = false;
    unsigned ctlGen = 0;
    unsigned frames = 0;
    uint32_t lastW = 0, lastH = 0;
    id<MTLTexture> cS = nil, dS = nil, mS = nil;  // fixed-size staging inputs (dynamic resolution)
};

static IUnityInterfaces *gIfs;
static IUnityGraphicsMetalV1 *gMtl;
IUnityGraphicsMetalV1 *gMtlForTimer;  // gputime.mm
static std::mutex &gMu = *new std::mutex;  // never destroyed: Unity's render thread can still call in during exit
static std::unordered_map<uint32_t, Slot> &gSlots = *new std::unordered_map<uint32_t, Slot>;  // never destroyed: releasing MetalFX scalers in exit-time destructors aborts (MPSGraph mutex already gone)
static std::atomic<uint32_t> gNextSlot{1};
static float gMaxScale = 2.0f;
static bool gTemporalOk = false;
// Sign/scale conventions HDRP uses for DLSS -> MetalFX. Overridable for verification runs (CS2_MFX_*).
static float gMvX = 1, gMvY = -1, gJx = 1, gJy = -1;

extern "C" void CS2FG_OnUpscale(id<MTLCommandBuffer> cb, id<MTLTexture> depth, id<MTLTexture> motion, uint32_t w, uint32_t h, float jx, float jy, int reset, uint32_t outW, uint32_t outH);
static void Log(const char *fmt, ...) {
    va_list ap; va_start(ap, fmt);
    fprintf(stderr, "[cs2-metalfx] "); vfprintf(stderr, fmt, ap); fputc('\n', stderr);
    va_end(ap);
}

static float EnvF(const char *n, float d) { const char *v = getenv(n); return v ? (float)atof(v) : d; }

struct Ctl { int own = 0, ae = 1, mv = 1, jit = 1, dr = 1, dbg = 0, exptex = 0; float pe = -1; unsigned gen = 0; };
static Ctl gCtl;
static void ReadCtl() {
    static unsigned n = 0; static char last[512] = "";
    const char *path = getenv("CS2_MFX_CTL");
    if (!path || (n++ % 30)) return;
    FILE *f = fopen(path, "r"); if (!f) return;
    char buf[512] = ""; size_t r = fread(buf, 1, sizeof buf - 1, f); fclose(f); buf[r] = 0;
    if (!strcmp(buf, last)) return;
    strcpy(last, buf);
    Ctl c; c.gen = gCtl.gen + 1;
    for (char *t = strtok(buf, " \n"); t; t = strtok(nullptr, " \n")) {
        char k[32]; float v;
        if (sscanf(t, "%31[^=]=%f", k, &v) != 2) continue;
        if (!strcmp(k, "ae")) c.ae = (int)v; else if (!strcmp(k, "mv")) c.mv = (int)v; else if (!strcmp(k, "jit")) c.jit = (int)v;
        else if (!strcmp(k, "dr")) c.dr = (int)v; else if (!strcmp(k, "dbg")) c.dbg = (int)v; else if (!strcmp(k, "pe")) c.pe = v;
        else if (!strcmp(k, "mvx")) gMvX = v; else if (!strcmp(k, "mvy")) gMvY = v; else if (!strcmp(k, "jx")) gJx = v; else if (!strcmp(k, "jy")) gJy = v;
        else if (!strcmp(k, "exptex")) c.exptex = (int)v; else if (!strcmp(k, "own")) c.own = (int)v;
    }
    gCtl = c;
    Log("ctl gen %u: ae=%d mv=%d jit=%d dr=%d dbg=%d pe=%.3f exptex=%d mvx=%.1f mvy=%.1f jx=%.1f jy=%.1f", c.gen, c.ae, c.mv, c.jit, c.dr, c.dbg, c.pe, c.exptex, gMvX, gMvY, gJx, gJy);
}
static id<MTLDevice> Device();
static id<MTLTexture> ExposureTex() {
    static id<MTLTexture> t = nil;
    if (!t) {
        MTLTextureDescriptor *d = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:MTLPixelFormatR16Float width:1 height:1 mipmapped:NO];
        d.usage = MTLTextureUsageShaderRead; d.storageMode = MTLStorageModeShared;
        t = [Device() newTextureWithDescriptor:d];
        uint16_t one = 0x3C00; [t replaceRegion:MTLRegionMake2D(0, 0, 1, 1) mipmapLevel:0 withBytes:&one bytesPerRow:2];
    }
    return t;
}

static id<MTLDevice> Device() {
    if (gMtl) return gMtl->MetalDevice();
    static id<MTLDevice> d = MTLCreateSystemDefaultDevice();
    return d;
}

static void Probe() {
    static bool done = false; if (done) return; done = true;
    id<MTLDevice> dev = Device();
    gTemporalOk = dev && NSClassFromString(@"MTLFXTemporalScalerDescriptor") &&
                  [MTLFXTemporalScalerDescriptor supportsDevice:dev];
    if (gTemporalOk) {
        if (@available(macOS 14.0, *)) gMaxScale = [MTLFXTemporalScalerDescriptor supportedInputContentMaxScaleForDevice:dev];
    }
    gMvX = EnvF("CS2_MFX_MVX", gMvX); gMvY = EnvF("CS2_MFX_MVY", gMvY);
    gJx = EnvF("CS2_MFX_JX", gJx); gJy = EnvF("CS2_MFX_JY", gJy);
    Log("device=%s temporal=%d maxScale=%.2f unityMetal=%d", dev ? dev.name.UTF8String : "nil", gTemporalOk, gMaxScale, gMtl != nullptr);
}

extern "C" void CS2LS_Show(const char *status);  // loadscreen.mm

extern "C" {

void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces *ifs) {
    CS2LS_Show("Starting the engine…");  // native loading screen over the black window while the engine boots (loadscreen.mm)
    gIfs = ifs;
    gMtl = ifs->Get<IUnityGraphicsMetalV1>();
    gMtlForTimer = gMtl;
    Log("UnityPluginLoad metal=%p", gMtl);
    // CS2_MONO_OPT=<mono --optimize list, relative to Mono's defaults, e.g. "abcrem,tailc">: extra JIT optimizations for every
    // method compiled from now on (Unity's embedded Mono ignores MONO_ENV_OPTIONS). Opt-in, off by default.
    if (const char *opt = getenv("CS2_MONO_OPT")) {
        auto parse = (uint32_t (*)(const char *))dlsym(RTLD_DEFAULT, "mono_parse_default_optimizations");
        auto set = (void (*)(int, uint32_t))dlsym(RTLD_DEFAULT, "mono_set_defaults");
        if (parse && set) { uint32_t o = parse(opt); set(0, o); Log("mono JIT optimizations '%s' -> 0x%08x", opt, o); }
        else Log("mono JIT optimizations: mono not found (parse=%p set=%p)", (void *)parse, (void *)set);
    }
}
void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload() {}

// Per-axis render scale for HDRP's DLSSQuality: MaximumPerformance=0, Balanced=1, MaximumQuality=2, UltraPerformance=3.
// MFX2 = half the pixels, MFX3 = a third, MFX4 = a quarter, MFX8 = an eighth.
// Dynamic render scale (per axis) set by the Mac settings' frame-time controller; 0 = use the quality setting.
// starts at the controller's maximum so HDRP creates its MetalFX context at the largest size (smaller sizes then fit it
// without a rebuild); the Mac settings set 0 when dynamic resolution is off. CS2_MFX_DYNSTART overrides.
static std::atomic<float> gDynScale{getenv("CS2_MFX_DYNSTART") ? (float)atof(getenv("CS2_MFX_DYNSTART")) : 0.8f};
extern "C" __attribute__((visibility("default"))) void CS2MFX_SetDynamicScale(float s) { gDynScale = s; }
static std::atomic<float> gDynMax{0.8f}, gCtxScale{0.f};
extern "C" __attribute__((visibility("default"))) void CS2MFX_SetDynamicMax(float s) { if (s > 0.2f && s <= 1.f) gDynMax = s; }
// render scale HDRP created its current MetalFX context at (inputs above it make HDRP rebuild the context)
extern "C" __attribute__((visibility("default"))) float CS2MFX_GetContextScale() { return gCtxScale.load(); }
static float ScaleFor(int q) {
    float dyn = gDynScale.load();
    if (dyn > 0.2f && dyn <= 1.f) { float minD = 1.0f / gMaxScale; return dyn < minD ? minD : dyn; }
    float s;
    switch (q) {
        case 2: s = 1.0f / sqrtf(2.0f); break;  // MFX2 (game label: Maximum Quality)
        case 1: s = 1.0f / sqrtf(3.0f); break;  // MFX3 (Balanced)
        case 0: s = 0.5f; break;                // MFX4 (Maximum Performance)
        case 3: s = 1.0f / sqrtf(8.0f); break;  // MFX8 (Ultra Performance), clamped to the device limit
        default: s = 0.5f;
    }
    float minS = 1.0f / gMaxScale;
    // Mac image floor: never render below 2/3 of the output per axis (MetalFX "Quality"); lower input looks grainy.
    // CS2_MFX_MINSCALE=<0..1> overrides (0 = the game's own choice).
    static float floorS = getenv("CS2_MFX_MINSCALE") ? (float)atof(getenv("CS2_MFX_MINSCALE")) : 2.0f / 3.0f;
    if (s < floorS) s = floorS;
    return s < minS ? minS : s;
}

bool UNITY_INTERFACE_EXPORT NVUP_InitApi(void *) { Probe(); return gTemporalOk; }
void UNITY_INTERFACE_EXPORT NVUP_ShutdownApi(void) {}
bool UNITY_INTERFACE_EXPORT NVUP_IsFeatureAvailable(int feature) { Probe(); return feature == 0 && gTemporalOk; }
uint32_t UNITY_INTERFACE_EXPORT NVUP_GetDeviceVersion(void) { return 4; }  // what HDRP 14 expects
uint32_t UNITY_INTERFACE_EXPORT NVUP_CreateFeatureSlot(void) { return gNextSlot++; }
int UNITY_INTERFACE_EXPORT NVUP_GetBaseEventId(void) { return kBaseEvent; }
uint32_t UNITY_INTERFACE_EXPORT NVUP_CreateDebugView(void) { return 1; }
void UNITY_INTERFACE_EXPORT NVUP_GetGraphicsDeviceDebugInfo(uint32_t, void *) {}
void UNITY_INTERFACE_EXPORT NVUP_DeleteDebugView(uint32_t) {}

bool UNITY_INTERFACE_EXPORT NVUP_GetOptimalSettings(uint32_t w, uint32_t h, int quality, Optimal *o) {
    Probe();
    float s = ScaleFor(quality);
    o->outW = (uint32_t)ceilf(w * s); o->outH = (uint32_t)ceilf(h * s);
    o->sharpness = 0;
    o->maxW = w; o->maxH = h;
    o->minW = (uint32_t)ceilf(w / gMaxScale); o->minH = (uint32_t)ceilf(h / gMaxScale);
    return true;
}

// HDRP allocates camera buffers as 2D arrays (XR slices); MetalFX takes plain 2D textures -> view of slice 0.
static id<MTLTexture> As2D(id<MTLTexture> t) {
    if (t.textureType == MTLTextureType2D) return t;
    return [t newTextureViewWithPixelFormat:t.pixelFormat textureType:MTLTextureType2D levels:NSMakeRange(0, 1) slices:NSMakeRange(0, 1)];
}

// HDRP's output texture is allocated at the largest size; with a smaller screen resolution only its top-left init.outW x outH
// is the frame. MetalFX writes its whole output texture, so it then renders into our own texture of that size, copied into place.
static NSUInteger OutW(const Slot &s, id<MTLTexture> out) { return s.init.outW && s.init.outW < out.width ? s.init.outW : out.width; }
static NSUInteger OutH(const Slot &s, id<MTLTexture> out) { return s.init.outH && s.init.outH < out.height ? s.init.outH : out.height; }
static bool EnsureScaler(Slot &s, id<MTLTexture> c, id<MTLTexture> d, id<MTLTexture> m, id<MTLTexture> out) {
    NSUInteger ow = OutW(s, out), oh = OutH(s, out);
    if (s.scaler && s.ctlGen == gCtl.gen && s.cf == c.pixelFormat && s.df == d.pixelFormat && s.mf == m.pixelFormat && s.of == out.pixelFormat &&
        s.iw == c.width && s.ih == c.height && s.ow == ow && s.oh == oh)
        return true;
    if (s.failed && s.iw == c.width && s.ow == ow) return false;
    s.scaler = nil; s.ownOut = nil; s.failed = false; s.ctlGen = gCtl.gen;
    s.cf = c.pixelFormat; s.df = d.pixelFormat; s.mf = m.pixelFormat; s.of = out.pixelFormat;
    s.iw = c.width; s.ih = c.height; s.ow = ow; s.oh = oh;
    MTLFXTemporalScalerDescriptor *desc = [MTLFXTemporalScalerDescriptor new];
    desc.colorTextureFormat = c.pixelFormat;
    desc.depthTextureFormat = d.pixelFormat;
    desc.motionTextureFormat = m.pixelFormat;
    desc.outputTextureFormat = out.pixelFormat;
    desc.inputWidth = c.width; desc.inputHeight = c.height;
    desc.outputWidth = ow; desc.outputHeight = oh;
    desc.autoExposureEnabled = gCtl.ae ? YES : NO;
    desc.inputContentPropertiesEnabled = YES;
    desc.inputContentMinScale = 1.0f;
    desc.inputContentMaxScale = gMaxScale;
    s.scaler = [desc newTemporalScalerWithDevice:Device()];
    if (!s.scaler) {
        s.failed = true;
        Log("slot %u: scaler creation FAILED in %lux%lu fmt c=%lu d=%lu m=%lu -> out %lux%lu fmt %lu", s.init.slot,
            (unsigned long)c.width, (unsigned long)c.height, (unsigned long)c.pixelFormat, (unsigned long)d.pixelFormat,
            (unsigned long)m.pixelFormat, (unsigned long)out.width, (unsigned long)out.height, (unsigned long)out.pixelFormat);
        return false;
    }
    MTLTextureUsage need = s.scaler.outputTextureUsage;
    if ((out.usage & need) != need || out.sampleCount != 1 || out.storageMode != MTLStorageModePrivate || gCtl.own || ow != out.width || oh != out.height) {
        MTLTextureDescriptor *td = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:out.pixelFormat
                                                                                       width:ow height:oh mipmapped:NO];
        td.usage = need; td.storageMode = MTLStorageModePrivate;
        s.ownOut = [Device() newTextureWithDescriptor:td];
    }
    Log("slot %u: init in %ux%u out %ux%u q=%d; scaler %lux%lu -> %lux%lu fmt c=%lu d=%lu m=%lu o=%lu, out usage %lu need %lu (%s)", s.init.slot,
        s.init.inW, s.init.inH, s.init.outW, s.init.outH, s.init.quality,
        (unsigned long)c.width, (unsigned long)c.height, (unsigned long)ow, (unsigned long)oh,
        (unsigned long)c.pixelFormat, (unsigned long)d.pixelFormat, (unsigned long)m.pixelFormat, (unsigned long)out.pixelFormat,
        (unsigned long)out.usage, (unsigned long)need, s.ownOut ? "via copy" : "direct");
    return true;
}

static id<MTLTexture> Stage(__strong id<MTLTexture> &dst, id<MTLTexture> src, NSUInteger w, NSUInteger h) {
    if (!dst || dst.width != w || dst.height != h || dst.pixelFormat != src.pixelFormat) {
        MTLTextureDescriptor *td = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:src.pixelFormat width:w height:h mipmapped:NO];
        td.usage = MTLTextureUsageShaderRead | MTLTextureUsageRenderTarget; td.storageMode = MTLStorageModePrivate;
        dst = [Device() newTextureWithDescriptor:td];
    }
    return dst;
}
static void Execute(const ExecData *e) {
    ReadCtl();
    if (!gMtl) { static bool w = false; if (!w) { w = true; Log("no IUnityGraphicsMetal; UnityPluginLoad was not called"); } return; }
    std::lock_guard<std::mutex> lk(gMu);
    auto it = gSlots.find(e->slot);
    if (it == gSlots.end()) return;
    Slot &s = it->second;
    id<MTLTexture> c = (__bridge id<MTLTexture>)s.tex[kTexColorIn];
    id<MTLTexture> out = (__bridge id<MTLTexture>)s.tex[kTexColorOut];
    id<MTLTexture> d = (__bridge id<MTLTexture>)s.tex[kTexDepth];
    id<MTLTexture> m = (__bridge id<MTLTexture>)s.tex[kTexMotion];
    if (!c || !out || !d || !m) {
        if (s.frames++ < 3) Log("slot %u: missing texture c=%p o=%p d=%p m=%p", e->slot, c, out, d, m);
        return;
    }
    @autoreleasepool {
        MTLPixelFormat df = d.pixelFormat;
        bool depthOk = df == MTLPixelFormatDepth32Float || df == MTLPixelFormatDepth32Float_Stencil8 || df == MTLPixelFormatDepth16Unorm;
        if (!depthOk || m.width < 1 || c.width > out.width) {
            if (s.frames++ < 3) Log("slot %u: unexpected inputs (depth fmt %lu, colour %lux%lu, out %lux%lu); frame skipped", e->slot,
                                    (unsigned long)df, (unsigned long)c.width, (unsigned long)c.height, (unsigned long)out.width, (unsigned long)out.height);
            return;
        }
        if (s.frames == 0)
            Log("slot %u: texture types c=%lu d=%lu m=%lu o=%lu", e->slot, (unsigned long)c.textureType, (unsigned long)d.textureType,
                (unsigned long)m.textureType, (unsigned long)out.textureType);
        c = As2D(c); d = As2D(d); m = As2D(m);
        id<MTLTexture> outView = As2D(out);
        if (s.init.outW) { float cs = (float)s.init.inW / (float)s.init.outW; if (s.init.outW >= 1000) gCtxScale = cs; }
        // dynamic resolution: HDRP hands inputs sized to this frame's render size; MetalFX keeps its history only while its
        // input size stays fixed, so the inputs are copied into staging textures of the largest size and the content rect varies
        NSUInteger sw = 0, sh = 0;
        if (gDynScale.load() > 0.f) {
            NSUInteger ow0 = OutW(s, outView), oh0 = OutH(s, outView);
            sw = MAX(c.width, (NSUInteger)ceilf(ow0 * gDynMax.load())); sh = MAX(c.height, (NSUInteger)ceilf(oh0 * gDynMax.load()));
            if (sw == c.width && sh == c.height) sw = sh = 0;
        }
        NSUInteger srcW = c.width, srcH = c.height;
        id<MTLTexture> dOrig = d, mOrig = m;  // frame generation keeps the unstaged depth/motion (its input size = content)
        id<MTLTexture> cIn = c, dIn = d, mIn = m;
        if (sw) { cIn = Stage(s.cS, c, sw, sh); dIn = Stage(s.dS, d, sw, sh); mIn = Stage(s.mS, m, sw, sh); }
        if (!EnsureScaler(s, cIn, dIn, mIn, outView)) return;
        id<MTLCommandBuffer> cb = gMtl->CurrentCommandBuffer();
        if (!cb) return;
        gMtl->EndCurrentCommandEncoder();
        if (sw) {
            id<MTLBlitCommandEncoder> b = [cb blitCommandEncoder];
            for (int k = 0; k < 3; k++) {
                id<MTLTexture> src = k == 0 ? c : k == 1 ? d : m, dst = k == 0 ? cIn : k == 1 ? dIn : mIn;
                [b copyFromTexture:src sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:MTLSizeMake(src.width, src.height, 1)
                         toTexture:dst destinationSlice:0 destinationLevel:0 destinationOrigin:MTLOriginMake(0, 0, 0)];
            }
            [b endEncoding];
            c = cIn; d = dIn; m = mIn;
        }
        static int dbgEnv = getenv("CS2_MFX_DEBUG") ? atoi(getenv("CS2_MFX_DEBUG")) : 0;
        int dbg = gCtl.dbg ? gCtl.dbg : dbgEnv;
        if (dbg == 1) {  // diagnostic: copy the low-res content into the output's top-left corner, no MetalFX
            id<MTLBlitCommandEncoder> b = [cb blitCommandEncoder];
            NSUInteger w = MIN((NSUInteger)e->subW, out.width), h = MIN((NSUInteger)e->subH, out.height);
            if (c.pixelFormat == out.pixelFormat)
                [b copyFromTexture:c sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:MTLSizeMake(w, h, 1)
                         toTexture:out destinationSlice:0 destinationLevel:0 destinationOrigin:MTLOriginMake(0, 0, 0)];
            [b endEncoding];
            return;
        }
        if (s.frames == 0)
            Log("usage c=%lu/%lu d=%lu/%lu m=%lu/%lu storage c=%lu d=%lu m=%lu o=%lu", (unsigned long)c.usage, (unsigned long)s.scaler.colorTextureUsage,
                (unsigned long)d.usage, (unsigned long)s.scaler.depthTextureUsage, (unsigned long)m.usage, (unsigned long)s.scaler.motionTextureUsage,
                (unsigned long)c.storageMode, (unsigned long)d.storageMode, (unsigned long)m.storageMode, (unsigned long)out.storageMode);
        id<MTLFXTemporalScaler> sc = s.scaler;
        sc.colorTexture = c; sc.depthTexture = d; sc.motionTexture = m;
        sc.outputTexture = s.ownOut ? s.ownOut : outView;
        sc.inputContentWidth = e->subW ? e->subW : srcW;
        sc.inputContentHeight = e->subH ? e->subH : srcH;
        sc.jitterOffsetX = gCtl.jit ? gJx * e->jitterX : 0;
        sc.jitterOffsetY = gCtl.jit ? gJy * e->jitterY : 0;
        sc.motionVectorScaleX = gCtl.mv ? gMvX * e->mvScaleX : 0;
        sc.motionVectorScaleY = gCtl.mv ? gMvY * e->mvScaleY : 0;
        sc.reset = e->reset != 0 || dbg == 2;
        sc.depthReversed = gCtl.dr ? (s.init.flags & 8) != 0 : NO;
        if (!gCtl.ae) sc.exposureTexture = ExposureTex();
        if (@available(macOS 13.3, *)) sc.preExposure = gCtl.pe >= 0 ? gCtl.pe : (e->preExposure > 0 ? e->preExposure : 1.0f);
        [sc encodeToCommandBuffer:cb];
        if (s.ownOut) {
            id<MTLBlitCommandEncoder> b = [cb blitCommandEncoder];
            [b copyFromTexture:s.ownOut sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0)
                    sourceSize:MTLSizeMake(s.ownOut.width, s.ownOut.height, 1) toTexture:out destinationSlice:0 destinationLevel:0
             destinationOrigin:MTLOriginMake(0, 0, 0)];
            [b endEncoding];
        }
        CS2FG_OnUpscale(cb, dOrig, mOrig, e->subW ? e->subW : srcW, e->subH ? e->subH : srcH, sc.jitterOffsetX, sc.jitterOffsetY, e->reset, (uint32_t)s.ow, (uint32_t)s.oh);
        bool changed = e->subW != s.lastW || e->subH != s.lastH;
        s.lastW = e->subW; s.lastH = e->subH;
        if (s.frames++ == 0 || changed || getenv("CS2_MFX_TRACE"))
            Log("slot %u exec: content %ux%u of %lux%lu -> %lux%lu jitter %.3f,%.3f mvScale %.0f,%.0f reset %d exp %.3f",
                e->slot, e->subW, e->subH, (unsigned long)c.width, (unsigned long)c.height, (unsigned long)out.width,
                (unsigned long)out.height, e->jitterX, e->jitterY, e->mvScaleX, e->mvScaleY, e->reset, e->preExposure);
    }
}

static void UNITY_INTERFACE_API OnRenderEvent(int ev, void *data) {
    switch (ev - kBaseEvent) {
        case kEvInit: {
            auto *in = (const InitData *)data;
            std::lock_guard<std::mutex> lk(gMu);
            Slot &s = gSlots[in->slot];
            s = Slot{}; s.init = *in;
            Log("init slot %u in %ux%u out %ux%u quality %d flags 0x%x", in->slot, in->inW, in->inH, in->outW, in->outH, in->quality, in->flags);
            break;
        }
        case kEvExecute: Execute((const ExecData *)data); break;
        case kEvDestroy: {
            std::lock_guard<std::mutex> lk(gMu);
            gSlots.erase((uint32_t)(uintptr_t)data);
            break;
        }
    }
}

// Texture binding: the managed side (Cs2MetalFX.MetalFXBridge) passes the native MTLTexture of each Unity texture.
// eventId = featureSlot<<16 | textureSlot<<1 | clearTable  (same packing as NVIDIA's CreateSetTextureUserData)
static void UNITY_INTERFACE_API OnSetTexture(int packed, void *mtlTexture) {
    uint32_t slot = ((uint32_t)packed >> 16) & 0xFFFF;
    int ts = (packed >> 1) & 0x7FFF;
    std::lock_guard<std::mutex> lk(gMu);
    auto it = gSlots.find(slot);
    if (it == gSlots.end()) return;
    if (packed & 1) for (auto &t : it->second.tex) t = nullptr;
    if (ts >= 0 && ts < kTexCount) it->second.tex[ts] = mtlTexture;
}

UnityRenderingEventAndData UNITY_INTERFACE_EXPORT NVUP_GetRenderEventCallback(void) { return OnRenderEvent; }
UnityRenderingEventAndData UNITY_INTERFACE_EXPORT NVUP_GetSetTextureEventCallback(void) { return OnSetTexture; }

}  // extern "C"
