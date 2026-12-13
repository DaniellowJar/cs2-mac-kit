// Semantic compatibility layer for the CoHTML "cohtml_Unity3DPlugin" ABI.
//
// The game's managed side (Colossal.UI -> cohtml.Net) drives the UI entirely
// through this ABI: Library -> UISystem -> View -> Binder, plus a JSON event
// stream (BeginEvent/Bind*/EndEvent) and reverse-P/Invoke callbacks. CoHTML
// itself is gone; this layer keeps the managed contract intact and forwards
// the observable behaviour to the native WebKit host.
//
// Scope note: this is not a reimplementation of CoHTML. It implements exactly
// the object graph, event dispatch and JSON wire format that cohtml.Net uses,
// so the shipped UI bundle can be driven by the real game bindings.

#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <pthread.h>
#include <dispatch/dispatch.h>
extern "C" void cs2_hide_webview(void); // ORCH diagnostic

#include <map>
#include <memory>
#include <string>
#include <vector>
#include <unordered_map>
#include <fstream>
#include <mutex>
#include <dlfcn.h>

#include "cs2_cohtml_bridge.h"
#include "cs2_webkit_host.h"

// ---------------------------------------------------------------------------
// Host entry points (implemented in macos_host.mm)
// ---------------------------------------------------------------------------
extern "C" bool cs2_webkit_host_eval(const char *javascript);

// ---------------------------------------------------------------------------
// Object model
// ---------------------------------------------------------------------------
namespace {

enum Kind {
    kParams = 1,
    kLibrary,
    kSystemSettings,
    kUISystem,
    kViewSettings,
    kView,
    kListener,
    kBinder,
    kCommonRenderingParams,
    kLibraryParams,
    kUnityPlugin,
};

struct Obj {
    Kind kind;
    explicit Obj(Kind k) : kind(k) {}
};

// CommonRenderingLibraryParams (RenderingLibraryParams derives from it) --
// the renoir/GPU rendering knobs. Values are stored but have no renderer.
struct CommonRenderingParams : Obj {
    bool allowMultipleRenderingThreads = false;
    bool renderingResourcesDebugNames = false;
    bool allowMultithreadedCommandProcessing = true;
    float pathTessellationThresholdRatio = 0.0f;
    uint32_t textAtlasWidth = 0;
    uint32_t textAtlasHeight = 0;
    bool preferSingleColorGlyphAtlas = false;
    bool preferGPUTessellator = true;
    uint32_t minPathAtlasSize = 0;
    uint32_t maxPathAtlasSize = 0;
    CommonRenderingParams() : Obj(kCommonRenderingParams) {}
};

// LibraryParams / LibraryParamsWithExternalRenderingLibrary -- owns the
// renoir params subobject and the file system / log plumbing used by the
// ExtendedLibraryParams ctor.
struct LibraryParamsObj : Obj {
    CommonRenderingParams *renoir = nullptr;
    LibraryParamsObj() : Obj(kLibraryParams) { renoir = new CommonRenderingParams(); }
    ~LibraryParamsObj() { delete renoir; }
};

// cohtml.Net.UnityPlugin -- singleton native instance. The managed side calls
// LoadModuleDependencies / EnableMemoryTracking and the rendering backend
// plumbing on it before any view is created.
struct UnityPluginObj : Obj {
    bool multithreadAware = false;
    bool shouldUseCSharpBackend = false;
    int colorSpace = 0;
    UnityPluginObj() : Obj(kUnityPlugin) {}
};
static UnityPluginObj *gUnityPlugin = nullptr;

// SWIG director delegate: void OnXxx(IntPtr swigId)
using DirectorFn = void (*)(void *self);
// cohtml.Net.BinderCallback: void(IntPtr binder, int callbackId, int argc)
using BinderCallback = void (*)(void *binder, int callbackId, int argumentsCount);

struct Listener : Obj {
    void *delegates[25];
    Listener() : Obj(kListener) { memset(delegates, 0, sizeof(delegates)); }
};

struct ViewSettings : Obj {
    uint32_t width = 1920;
    uint32_t height = 1080;
    void *listener = nullptr;
    ViewSettings() : Obj(kViewSettings) {}
};

// ---------------------------------------------------------------------------
// Incoming JSON (page -> managed event arguments)
// ---------------------------------------------------------------------------

struct JVal {
    enum Type { Null, Bool, Number, Str, Array, Object } type = Null;
    bool boolVal = false;
    bool isInt = false;
    double num = 0.0;
    int64_t intVal = 0;
    std::string str;
    std::vector<std::shared_ptr<JVal>> arr;
    std::vector<std::pair<std::string, std::shared_ptr<JVal>>> obj;
};

struct JsonParser {
    const char *p;
    explicit JsonParser(const char *s) : p(s) {}
    void Skip() { while (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r') ++p; }
    bool Lit(const char *s) {
        size_t n = strlen(s);
        if (strncmp(p, s, n) == 0) { p += n; return true; }
        return false;
    }
    std::shared_ptr<JVal> Parse() {
        Skip();
        if (*p == '\0') return nullptr;
        switch (*p) {
            case 'n': return Lit("null") ? MakeNull() : nullptr;
            case 't': if (Lit("true")) { auto v = MakeNull(); v->type = JVal::Bool; v->boolVal = true; return v; } return nullptr;
            case 'f': if (Lit("false")) { auto v = MakeNull(); v->type = JVal::Bool; v->boolVal = false; return v; } return nullptr;
            case '"': {
                auto v = MakeNull();
                v->type = JVal::Str;
                ParseString(v->str);
                return v;
            }
            case '[': {
                ++p;
                auto v = MakeNull();
                v->type = JVal::Array;
                Skip();
                if (*p == ']') { ++p; return v; }
                while (true) {
                    Skip();
                    auto e = Parse();
                    if (!e) return nullptr;
                    v->arr.push_back(e);
                    Skip();
                    if (*p == ',') { ++p; continue; }
                    if (*p == ']') { ++p; return v; }
                    return nullptr;
                }
            }
            case '{': {
                ++p;
                auto v = MakeNull();
                v->type = JVal::Object;
                Skip();
                if (*p == '}') { ++p; return v; }
                while (true) {
                    Skip();
                    std::string key;
                    if (*p != '"' || !ParseString(key)) return nullptr;
                    Skip();
                    if (*p != ':') return nullptr;
                    ++p;
                    auto e = Parse();
                    if (!e) return nullptr;
                    v->obj.emplace_back(key, e);
                    Skip();
                    if (*p == ',') { ++p; continue; }
                    if (*p == '}') { ++p; return v; }
                    return nullptr;
                }
            }
            default: {
                char *end = nullptr;
                double d = strtod(p, &end);
                if (end == p) return nullptr;
                p = end;
                auto v = MakeNull();
                v->type = JVal::Number;
                v->num = d;
                v->intVal = static_cast<int64_t>(d);
                v->isInt = (static_cast<double>(v->intVal) == d);
                return v;
            }
        }
    }

private:
    static std::shared_ptr<JVal> MakeNull() { return std::make_shared<JVal>(); }
    bool ParseString(std::string &out) {
        if (*p != '"') return false;
        ++p;
        out.clear();
        while (*p && *p != '"') {
            if (*p == '\\' && p[1]) {
                ++p;
                switch (*p) {
                    case 'n': out.push_back('\n'); break;
                    case 't': out.push_back('\t'); break;
                    case 'r': out.push_back('\r'); break;
                    case 'b': out.push_back('\b'); break;
                    case 'f': out.push_back('\f'); break;
                    case '/': out.push_back('/'); break;
                    case '"': out.push_back('"'); break;
                    case '\\': out.push_back('\\'); break;
                    case 'u': {
                        unsigned code = 0;
                        for (int i = 0; i < 4 && p[1]; ++i) { ++p; code = code * 16 + Hex(*p); }
                        ++p;
                        if (code < 0x80) {
                            out.push_back(static_cast<char>(code));
                        } else if (code < 0x800) {
                            out.push_back(static_cast<char>(0xC0 | (code >> 6)));
                            out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                        } else {
                            out.push_back(static_cast<char>(0xE0 | (code >> 12)));
                            out.push_back(static_cast<char>(0x80 | ((code >> 6) & 0x3F)));
                            out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                        }
                        break;
                    }
                    default: out.push_back(*p); break;
                }
                ++p;
            } else {
                out.push_back(*p++);
            }
        }
        if (*p == '"') ++p;
        return true;
    }
    static int Hex(char c) {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return 0;
    }
};

// Reader state for the cohtmlNative.Read* P/Invokes. One frame per open
// array/map; the bottom frame holds the event's top-level arguments.
struct ReaderFrame {
    std::shared_ptr<JVal> container;
    size_t index = 0;
    bool atKey = true;
    JVal *selected = nullptr;
};

struct Binder : Obj {
    std::string eventName;
    std::string json;
    int declaredArgs = 0;
    int boundArgs = 0;
    bool inEvent = false;
    // container stack: 'a' = array, 'o' = object
    std::string stack;
    std::vector<bool> first;
    std::vector<bool> expectKey;
    std::vector<ReaderFrame> readerFrames;
    JVal scratch;
    Binder() : Obj(kBinder) {}
};

struct EventSlot {
    BinderCallback callback = nullptr;
    int id = 0;
};

struct PendingPageEvent {
    std::string name;
    std::string args;
};

struct View : Obj {
    uint32_t id = 0;
    uint32_t width = 1920;
    uint32_t height = 1080;
    Listener *listener = nullptr;
    Binder *binder = nullptr;
    bool ready = false;
    std::string loadedUrl;
    std::multimap<std::string, EventSlot> events;
    std::multimap<std::string, EventSlot> calls;
    std::vector<std::string> initialScripts;
    View() : Obj(kView) {}
};

std::vector<View *> gViews;
std::vector<PendingPageEvent> gPendingPageEvents;
bool gHostStarted = false;

template <typename T>
inline T *as(void *p, Kind kind) {
    if (p == nullptr) return nullptr;
    Obj *o = static_cast<Obj *>(p);
    if (o->kind != kind) return nullptr;
    return static_cast<T *>(o);
}

// ---------------------------------------------------------------------------
// Minimal JSON writer
// ---------------------------------------------------------------------------
std::string JsonEscape(const char *value) {
    std::string out;
    if (value == nullptr) return "null";
    out.push_back('"');
    for (const unsigned char *p = reinterpret_cast<const unsigned char *>(value); *p; ++p) {
        switch (*p) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            case '\b': out += "\\b"; break;
            case '\f': out += "\\f"; break;
            default:
                if (*p < 0x20) {
                    char buf[8];
                    snprintf(buf, sizeof(buf), "\\u%04x", *p);
                    out += buf;
                } else {
                    out.push_back(static_cast<char>(*p));
                }
        }
    }
    out.push_back('"');
    return out;
}

void BinderSeparator(Binder *b) {
    if (b->first.empty()) return;
    if (b->stack.empty()) {
        if (b->boundArgs++ > 0) b->json += ",";
        return;
    }
    size_t top = b->first.size() - 1;
    if (b->stack[top] == 'a') {
        if (b->first[top]) {
            b->first[top] = false;
        } else {
            b->json += ",";
        }
    } else {
        // object: alternating key/value
        if (b->expectKey[top]) {
            if (b->first[top]) {
                b->first[top] = false;
            } else {
                b->json += ",";
            }
            b->expectKey[top] = false;
        } else {
            b->json += ":";
            b->expectKey[top] = true;
        }
    }
}

void BinderPush(Binder *b, const std::string &literal) {
    BinderSeparator(b);
    b->json += literal;
}

void BinderOpen(Binder *b, char kind) {
    BinderSeparator(b);
    b->json += (kind == 'a') ? "[" : "{";
    b->stack.push_back(kind);
    b->first.push_back(true);
    b->expectKey.push_back(kind == 'o');
}

void BinderClose(Binder *b) {
    if (b->stack.empty()) return;
    char kind = b->stack.back();
    b->stack.pop_back();
    b->first.pop_back();
    b->expectKey.pop_back();
    b->json += (kind == 'a') ? "]" : "}";
}

std::string JsString(const std::string &value) { return JsonEscape(value.c_str()); }

// ---------------------------------------------------------------------------
// JS bridge
// ---------------------------------------------------------------------------
void Eval(const std::string &script) {
    if (!script.empty()) {
        fprintf(stderr, "[cs2-shim] Eval: %.120s\n", script.c_str());
        fflush(stderr);
        cs2_webkit_host_eval(script.c_str());
        fprintf(stderr, "[cs2-shim] Eval done\n");
        fflush(stderr);
    }
}

// While a synchronous page call (subscribe) runs managed handlers, page-bound
// events are collected here and returned to the page in the call's result,
// matching cohtml where engine.trigger runs C# handlers synchronously.
std::vector<std::pair<std::string, std::string>> *gCapture = nullptr;

void EmitEventToPage(View *view, const std::string &name, const std::string &argsArray) {
    if (view == nullptr) return;
    if (gCapture != nullptr) {
        gCapture->push_back({name, argsArray.empty() ? "[]" : argsArray});
        return;
    }
    std::string script = "window.engine&&window.engine._nativeTrigger(";
    script += JsString(name);
    script += ",";
    script += argsArray.empty() ? "[]" : argsArray;
    script += ");";
    Eval(script);
}

}  // namespace

// ---------------------------------------------------------------------------
// Lifecycle objects
// ---------------------------------------------------------------------------
extern "C" {

void *CSharp_new_SystemSettings(void) { return new Obj(kSystemSettings); }
void CSharp_delete_SystemSettings(void *p) { delete static_cast<Obj *>(p); }

void *CSharp_new_ViewSettings(void) { return new ViewSettings(); }
void CSharp_delete_ViewSettings(void *p) { delete as<ViewSettings>(p, kViewSettings); }

void CSharp_ViewSettings_Width_set(void *p, uint32_t value) {
    if (auto *s = as<ViewSettings>(p, kViewSettings)) s->width = value;
}
uint32_t CSharp_ViewSettings_Width_get(void *p) {
    auto *s = as<ViewSettings>(p, kViewSettings);
    return s ? s->width : 0;
}
void CSharp_ViewSettings_Height_set(void *p, uint32_t value) {
    if (auto *s = as<ViewSettings>(p, kViewSettings)) s->height = value;
}
uint32_t CSharp_ViewSettings_Height_get(void *p) {
    auto *s = as<ViewSettings>(p, kViewSettings);
    return s ? s->height : 0;
}
void CSharp_ViewSettings_Listener_set(void *p, void *listener) {
    if (auto *s = as<ViewSettings>(p, kViewSettings)) s->listener = listener;
}
void *CSharp_ViewSettings_Listener_get(void *p) {
    auto *s = as<ViewSettings>(p, kViewSettings);
    return s ? s->listener : nullptr;
}

void *CSharp_new_IViewListener(void) { return new Listener(); }
void CSharp_delete_IViewListener(void *p) { delete as<Listener>(p, kListener); }

void CSharp_IViewListener_director_connect(void *p, void *d0, void *d1, void *d2, void *d3,
                                           void *d4, void *d5, void *d6, void *d7, void *d8,
                                           void *d9, void *d10, void *d11, void *d12, void *d13,
                                           void *d14, void *d15, void *d16, void *d17, void *d18,
                                           void *d19, void *d20, void *d21, void *d22, void *d23,
                                           void *d24) {
    auto *l = as<Listener>(p, kListener);
    if (l == nullptr) return;
    void *table[25] = {d0,  d1,  d2,  d3,  d4,  d5,  d6,  d7,  d8,  d9,  d10, d11, d12,
                       d13, d14, d15, d16, d17, d18, d19, d20, d21, d22, d23, d24};
    memcpy(l->delegates, table, sizeof(table));
}

// SWIG callback registration (required at static init of cohtml.Net).
void SWIGRegisterExceptionCallbacks_cohtmlNative(void *app, void *arith, void *div,
                                                 void *indexOut, void *invalidCast,
                                                 void *invalidOp, void *io, void *nullRef,
                                                 void *oom, void *overflow, void *system) {
    (void)app;
    (void)arith;
    (void)div;
    (void)indexOut;
    (void)invalidCast;
    (void)invalidOp;
    (void)io;
    (void)nullRef;
    (void)oom;
    (void)overflow;
    (void)system;
}
void SWIGRegisterExceptionArgumentCallbacks_cohtmlNative(void *arg, void *argNull,
                                                         void *argOutOfRange) {
    (void)arg;
    (void)argNull;
    (void)argOutOfRange;
}
void SWIGRegisterStringCallback_cohtmlNative(void *stringDelegate) { (void)stringDelegate; }

// ---------------------------------------------------------------------------
// Library params object graph. ExtendedLibraryParams..ctor builds a
// cohtml.Net.LibraryParams and sets renoir knobs through the Common-/
// RenderingLibraryParams SWIG wrapper. The RenoirLibraryParams getter must
// return a non-null pointer or the managed code null-derefs.
// ---------------------------------------------------------------------------
void *CSharp_new_CommonRenderingLibraryParams(void) { return new CommonRenderingParams(); }
void CSharp_delete_CommonRenderingLibraryParams(void *p) {
    delete as<CommonRenderingParams>(p, kCommonRenderingParams);
}
void *CSharp_new_RenderingLibraryParams(void) { return new CommonRenderingParams(); }
void CSharp_delete_RenderingLibraryParams(void *p) {
    delete as<CommonRenderingParams>(p, kCommonRenderingParams);
}
void *CSharp_RenderingLibraryParams_SWIGUpcast(void *p) { return p; }
void *CSharp_CommonRenderingLibraryParams_SWIGUpcast(void *p) { return p; }

void CSharp_CommonRenderingLibraryParams_AllowMultipleRenderingThreads_set(void *p, int32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams))
        o->allowMultipleRenderingThreads = v != 0;
}
int32_t CSharp_CommonRenderingLibraryParams_AllowMultipleRenderingThreads_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->allowMultipleRenderingThreads : 0;
}
void CSharp_CommonRenderingLibraryParams_SetRenderingResourcesDebugNames_set(void *p, int32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams))
        o->renderingResourcesDebugNames = v != 0;
}
int32_t CSharp_CommonRenderingLibraryParams_SetRenderingResourcesDebugNames_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->renderingResourcesDebugNames : 0;
}
void CSharp_CommonRenderingLibraryParams_AllowMultithreadedCommandProcessing_set(void *p,
                                                                                 int32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams))
        o->allowMultithreadedCommandProcessing = v != 0;
}
int32_t CSharp_CommonRenderingLibraryParams_AllowMultithreadedCommandProcessing_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->allowMultithreadedCommandProcessing : 0;
}
void CSharp_CommonRenderingLibraryParams_PathTessellationThresholdRatio_set(void *p, float v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams))
        o->pathTessellationThresholdRatio = v;
}
float CSharp_CommonRenderingLibraryParams_PathTessellationThresholdRatio_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->pathTessellationThresholdRatio : 0.0f;
}
void CSharp_CommonRenderingLibraryParams_TextAtlasWidth_set(void *p, uint32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams)) o->textAtlasWidth = v;
}
uint32_t CSharp_CommonRenderingLibraryParams_TextAtlasWidth_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->textAtlasWidth : 0;
}
void CSharp_CommonRenderingLibraryParams_TextAtlasHeight_set(void *p, uint32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams)) o->textAtlasHeight = v;
}
uint32_t CSharp_CommonRenderingLibraryParams_TextAtlasHeight_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->textAtlasHeight : 0;
}
void CSharp_CommonRenderingLibraryParams_PreferSingleColorGlyphAtlas_set(void *p, int32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams))
        o->preferSingleColorGlyphAtlas = v != 0;
}
int32_t CSharp_CommonRenderingLibraryParams_PreferSingleColorGlyphAtlas_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->preferSingleColorGlyphAtlas : 0;
}
void CSharp_CommonRenderingLibraryParams_PreferGPUTessellator_set(void *p, int32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams))
        o->preferGPUTessellator = v != 0;
}
int32_t CSharp_CommonRenderingLibraryParams_PreferGPUTessellator_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->preferGPUTessellator : 0;
}
void CSharp_CommonRenderingLibraryParams_MinPathAtlasSize_set(void *p, uint32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams)) o->minPathAtlasSize = v;
}
uint32_t CSharp_CommonRenderingLibraryParams_MinPathAtlasSize_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->minPathAtlasSize : 0;
}
void CSharp_CommonRenderingLibraryParams_MaxPathAtlasSize_set(void *p, uint32_t v) {
    if (auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams)) o->maxPathAtlasSize = v;
}
uint32_t CSharp_CommonRenderingLibraryParams_MaxPathAtlasSize_get(void *p) {
    auto *o = as<CommonRenderingParams>(p, kCommonRenderingParams);
    return o ? o->maxPathAtlasSize : 0;
}

void *CSharp_new_LibraryParams(void) { return new LibraryParamsObj(); }
void CSharp_delete_LibraryParams(void *p) { delete as<LibraryParamsObj>(p, kLibraryParams); }
void *CSharp_LibraryParams_SWIGUpcast(void *p) { return p; }
void *CSharp_new_LibraryParamsWithExternalRenderingLibrary(void) { return new LibraryParamsObj(); }
void CSharp_delete_LibraryParamsWithExternalRenderingLibrary(void *p) {
    delete as<LibraryParamsObj>(p, kLibraryParams);
}
void *CSharp_LibraryParamsWithExternalRenderingLibrary_SWIGUpcast(void *p) { return p; }

void *CSharp_LibraryParams_RenoirLibraryParams_get(void *p) {
    auto *o = as<LibraryParamsObj>(p, kLibraryParams);
    return o ? o->renoir : nullptr;
}
void CSharp_LibraryParams_RenoirLibraryParams_set(void *p, void *renoir) {
    auto *o = as<LibraryParamsObj>(p, kLibraryParams);
    if (o != nullptr) o->renoir = as<CommonRenderingParams>(renoir, kCommonRenderingParams);
}

// ---------------------------------------------------------------------------
// UnityPlugin singleton
// ---------------------------------------------------------------------------
void *CSharp_UnityPlugin_NativeInstance(void) {
    if (gUnityPlugin == nullptr) gUnityPlugin = new UnityPluginObj();
    return gUnityPlugin;
}
void CSharp_UnityPlugin_EnableMemoryTracking(int32_t enabled) { (void)enabled; }
void CSharp_UnityPlugin_SetRenderTextureData(void *p, void *tex, uint32_t w, uint32_t h,
                                             uint32_t aa, uint32_t wide) {
    (void)p; (void)tex; (void)w; (void)h; (void)aa; (void)wide;
}
void CSharp_UnityPlugin_SetUserBackground(void *p, uint32_t sys, uint32_t view, void *tex,
                                          uint32_t w, uint32_t h, int32_t fmt, uint32_t flip) {
    (void)p; (void)sys; (void)view; (void)tex; (void)w; (void)h; (void)fmt; (void)flip;
}
void CSharp_UnityPlugin_ProcessResources(void *p) { (void)p; }
void CSharp_UnityPlugin_OnEditorQuit(void *p) { (void)p; }
void CSharp_UnityPlugin_DestroySystems(void *p) { (void)p; }
void CSharp_UnityPlugin_OnApplicationQuit(void *p) { (void)p; }
void CSharp_UnityPlugin_UnityRenderEvent(void *p, int32_t eventId) { (void)p; (void)eventId; }
void CSharp_UnityPlugin_SetShouldUseCSharpBackend(void *p, int32_t v) {
    if (auto *o = as<UnityPluginObj>(p, kUnityPlugin)) o->shouldUseCSharpBackend = v != 0;
}
void CSharp_UnityPlugin_SetLibraryMultithreadAwareness(void *p, int32_t v) {
    if (auto *o = as<UnityPluginObj>(p, kUnityPlugin)) o->multithreadAware = v != 0;
}
void CSharp_UnityPlugin_SetActiveColorSpace(void *p, int32_t v) {
    if (auto *o = as<UnityPluginObj>(p, kUnityPlugin)) o->colorSpace = v;
}
void *CSharp_UnityPlugin_GetLogHandler(void *p) {
    (void)p;
    return nullptr;
}

void *CSharp_Library_Initialize(const char *name, void *params, void *logHandler) {
    (void)name;
    (void)params;
    (void)logHandler;
    fprintf(stderr, "[cs2-shim] Library_Initialize\n");
    return new Obj(kLibrary);
}

void *CSharp_Library_Uninitialize(void *p) {
    (void)p;
    return nullptr;
}

void *CSharp_Library_CreateSystem(void *library, void *settings) {
    (void)library;
    (void)settings;
    fprintf(stderr, "[cs2-shim] Library_CreateSystem\n");
    return new Obj(kUISystem);
}

uint32_t CSharp_UISystem_GetId(void *p) { (void)p; return 1; }
void CSharp_UISystem_SetId(void *p, uint32_t id) { (void)p; (void)id; }
void CSharp_UISystem_Destroy(void *p) { (void)p; }
void CSharp_UISystem_ClearCachedUnusedImages(void *p) { (void)p; }
void CSharp_UISystem_UpdateGamepadState(void *p, uint32_t id, float *axes, float *buttons) {
    (void)p;
    (void)id;
    (void)axes;
    (void)buttons;
}
void CSharp_UISystem_UnregisterGamepad(void *p, uint32_t id) {
    (void)p;
    (void)id;
}
void CSharp_UISystem_RegisterGamepad(void *p, uint32_t id, void *gamepad, uint32_t axes,
                                     uint32_t buttons) {
    (void)p;
    (void)id;
    (void)gamepad;
    (void)axes;
    (void)buttons;
}

void *CSharp_UISystem_CreateView(void *uisystem, void *settingsPtr, uint32_t id) {
    (void)uisystem;
    auto *settings = as<ViewSettings>(settingsPtr, kViewSettings);
    auto *view = new View();
    view->id = id;
    if (settings != nullptr) {
        view->width = settings->width;
        view->height = settings->height;
        view->listener = as<Listener>(settings->listener, kListener);
    }
    view->binder = new Binder();

    if (!gHostStarted) {
        const char *root = getenv("CS2_UI_ROOT");
        if (cs2_webkit_host_start(root)) {
            gHostStarted = true;
            fprintf(stderr, "[cs2-shim] webkit host started (root=%s)\n",
                    root ? root : "<default>");
        } else {
            fprintf(stderr, "[cs2-shim] webkit host failed to start\n");
        }
    }
    cs2_webkit_host_resize(view->width, view->height);
    gViews.push_back(view);
    fprintf(stderr, "[cs2-shim] CreateView id=%u size=%ux%u listener=%p\n", id, view->width,
            view->height, view->listener);
    return view;
}

uint32_t CSharp_View_GetId(void *p) {
    auto *v = as<View>(p, kView);
    return v ? v->id : 0;
}
int32_t CSharp_View_GetTaskFamilyId(void *p) { (void)p; return 1; }

void CSharp_View_LoadURL(void *p, const char *url) {
    auto *v = as<View>(p, kView);
    fprintf(stderr, "[cs2-shim] LoadURL %s\n", url ? url : "(null)");
    if (v == nullptr) return;
    // The document is already served by the host from the shipped bundle.
    // Director callbacks (OnFinishLoad / OnDOMBuilt / OnReadyForBindings) are
    // delivered from the host's page-ready hook, matching CoHTML's async model.
    if (url != nullptr) v->loadedUrl = url;
}

void CSharp_View_Reload(void *p) { (void)p; }
void CSharp_View_UnloadDocument(void *p) { (void)p; }
void CSharp_View_ClearNavigationHistory(void *p) { (void)p; }
void CSharp_View_OnListenerLost(void *p) { (void)p; }
void CSharp_View_EnableRendering(void *p, int32_t enable) { (void)p; (void)enable; }
void CSharp_View_TerminateScriptExecution(void *p) { (void)p; }
void CSharp_View_ResetCustomMediaFeatures(void *p) { (void)p; }
int32_t CSharp_View_SetCustomMediaFeature(void *p, const char *a, const char *b) {
    (void)p;
    (void)a;
    (void)b;
    return 1;
}

void CSharp_View_Resize(void *p, uint32_t width, uint32_t height) {
    auto *v = as<View>(p, kView);
    if (v == nullptr) return;
    v->width = width;
    v->height = height;
    cs2_webkit_host_resize(width, height);
}

uint32_t CSharp_View_GetWidth(void *p) {
    auto *v = as<View>(p, kView);
    return v ? v->width : 0;
}
uint32_t CSharp_View_GetHeight(void *p) {
    auto *v = as<View>(p, kView);
    return v ? v->height : 0;
}
void CSharp_View_SetUserBackgroundOffset(void *p, float x, float y) {
    (void)p;
    (void)x;
    (void)y;
}
void CSharp_View_SetResolutionForRendering(void *p, uint32_t w, uint32_t h) {
    (void)p;
    (void)w;
    (void)h;
}

void CSharp_View_ExecuteScript(void *p, const char *script) {
    (void)p;
    if (script != nullptr) Eval(script);
}

void CSharp_View_AddInitialScript(void *p, const char *script) {
    auto *v = as<View>(p, kView);
    if (v == nullptr || script == nullptr) return;
    v->initialScripts.push_back(script);
}

void CSharp_View_ResetInitialScripts(void *p) {
    if (auto *v = as<View>(p, kView)) v->initialScripts.clear();
}

int32_t CSharp_View_SynchronizeModels(void *p) { (void)p; return 1; }

int32_t CSharp_View_IsReadyForBindings(void *p) {
    auto *v = as<View>(p, kView);
    return (v != nullptr && v->ready) ? 1 : 0;
}

int DispatchToView(View *view, const std::string &name, const std::string &argsJson) {
    Binder *b = view->binder;
    std::shared_ptr<JVal> args;
    if (b != nullptr) {
        JsonParser parser(argsJson.empty() ? "[]" : argsJson.c_str());
        args = parser.Parse();
        if (!args) args = std::make_shared<JVal>();
        if (args->type != JVal::Array) {
            auto wrap = std::make_shared<JVal>();
            wrap->type = JVal::Array;
            wrap->arr.push_back(args);
            args = wrap;
        }
    }
    int invoked = 0;
    // Copy the matching slots first: callbacks re-enter the shim and can
    // register/unregister events (mutating view->events) or delete the view.
    // Iterating the live multimap across the call is iterator invalidation
    // (note 020: cohtml shim re-entrant mutation -> heap corruption).
    {
        std::vector<EventSlot> slots;
        auto range = view->events.equal_range(name);
        for (auto it = range.first; it != range.second; ++it) slots.push_back(it->second);
        for (const auto &slot : slots) {
            if (slot.callback == nullptr) continue;
            if (b != nullptr) {
                ReaderFrame frame;
                frame.container = args;
                b->readerFrames.push_back(frame);
            }
            slot.callback(b, slot.id, 0);
            if (b != nullptr) b->readerFrames.pop_back();
            ++invoked;
        }
    }
    {
        std::vector<EventSlot> slots;
        auto range = view->calls.equal_range(name);
        for (auto it = range.first; it != range.second; ++it) slots.push_back(it->second);
        for (const auto &slot : slots) {
            if (slot.callback == nullptr) continue;
            if (b != nullptr) {
                ReaderFrame frame;
                frame.container = args;
                b->readerFrames.push_back(frame);
            }
            slot.callback(b, slot.id, 0);
            if (b != nullptr) b->readerFrames.pop_back();
            ++invoked;
        }
    }
    return invoked;
}

void *CSharp_View_GetBinder(void *p) {
    auto *v = as<View>(p, kView);
    fprintf(stderr, "[cs2-shim] GetBinder view=%p binder=%p\n", p, v ? v->binder : nullptr);
    fflush(stderr);
    return v ? v->binder : nullptr;
}

void *CSharp_View_BindCallImpl(void *p, const char *name, void *callback, int32_t id) {
    auto *v = as<View>(p, kView);
    if (v == nullptr || name == nullptr) return nullptr;
    fprintf(stderr, "[cs2-shim] BindCall %s id=%d\n", name, id);
    fflush(stderr);
    EventSlot slot;
    slot.callback = reinterpret_cast<BinderCallback>(callback);
    slot.id = id;
    v->calls.insert(std::make_pair(std::string(name), slot));
    return reinterpret_cast<void *>(static_cast<uintptr_t>(id) + 0x1000);
}

void *CSharp_View_RegisterForEventImpl(void *p, const char *name, void *callback, int32_t id) {
    auto *v = as<View>(p, kView);
    if (v == nullptr || name == nullptr) return nullptr;
    fprintf(stderr, "[cs2-shim] RegisterEvent %s id=%d\n", name, id);
    fflush(stderr);
    EventSlot slot;
    slot.callback = reinterpret_cast<BinderCallback>(callback);
    slot.id = id;
    fprintf(stderr, "[cs2-shim] RegisterEvent insert-begin %s count=%zu\n",
            name, v->events.size());
    fflush(stderr);
    v->events.insert(std::make_pair(std::string(name), slot));
    fprintf(stderr, "[cs2-shim] RegisterEvent insert-end %s count=%zu\n",
            name, v->events.size());
    fflush(stderr);
    // The page-side bridge supplies synchronous defaults, but managed
    // ValueBinding still needs its subscribe callback to become active. Drain
    // that callback after the current binding attachment stack returns.
    std::vector<PendingPageEvent> toDispatch;
    for (auto it = gPendingPageEvents.begin(); it != gPendingPageEvents.end();) {
        if (it->name == name) {
            toDispatch.push_back(std::move(*it));
            it = gPendingPageEvents.erase(it);
        } else {
            ++it;
        }
    }
    for (const auto &pending : toDispatch) {
        View *target = v;
        std::string pendingName = pending.name;
        std::string pendingArgs = pending.args;
        dispatch_async(dispatch_get_main_queue(), ^{
            // The view may have been deleted while the block was queued;
            // re-check membership before touching it.
            bool alive = false;
            for (View *gv : gViews) {
                if (gv == target) { alive = true; break; }
            }
            if (alive) DispatchToView(target, pendingName, pendingArgs);
        });
    }
    return reinterpret_cast<void *>(static_cast<uintptr_t>(id) + 0x2000);
}

void CSharp_View_TriggerEvent(void *p, const char *name) {
    auto *v = as<View>(p, kView);
    if (v == nullptr || name == nullptr) return;
    EmitEventToPage(v, name, "");
}

void CSharp_View_UnbindCall(void *p, void *handle) { (void)p; (void)handle; }
void CSharp_View_UnregisterFromEvent(void *p, void *handle) { (void)p; (void)handle; }
void CSharp_View_DestroyExposedArray(void *p, void *array) { (void)p; (void)array; }
void CSharp_View_MarkViewForDestroyInternal(void *p, uint32_t systemId) {
    (void)p;
    (void)systemId;
}

void CSharp_delete_View(void *p) {
    auto *v = as<View>(p, kView);
    if (v == nullptr) return;
    for (size_t i = 0; i < gViews.size(); ++i) {
        if (gViews[i] == v) {
            gViews.erase(gViews.begin() + static_cast<long>(i));
            break;
        }
    }
    delete v->binder;
    delete v;
}

// ---------------------------------------------------------------------------
// JSON event stream (managed -> page)
// ---------------------------------------------------------------------------
void CSharp_BeginEvent(void *binderPtr, const char *name, int32_t arguments) {
    auto *b = as<Binder>(binderPtr, kBinder);
    if (b == nullptr) return;
    fprintf(stderr, "[cs2-shim] BeginEvent %s argc=%d\n", name ? name : "(null)", arguments);
    fflush(stderr);
    b->eventName = name ? name : "";
    b->json.clear();
    b->declaredArgs = arguments;
    b->boundArgs = 0;
    b->inEvent = true;
    b->stack.clear();
    b->first.clear();
    b->expectKey.clear();
    b->json.push_back('[');
    b->stack.push_back('a');
    b->first.push_back(true);
    b->expectKey.push_back(false);
}

void CSharp_EndEvent(void *binderPtr) {
    auto *b = as<Binder>(binderPtr, kBinder);
    if (b == nullptr || !b->inEvent) return;
    while (!b->stack.empty()) BinderClose(b);
    b->inEvent = false;
    // First-boot offline defaults for values whose managed providers depend on
    // unavailable Steam/PDX/ECS state. Keep the original binding names and
    // wire format, but ensure the shipped React bundle receives the shape it
    // expects on its initial render.
    // ORCH scaffolding: the managed activeUI binding stays "Menu" on this port even
    // after a real load reaches WorldReady. Once the loading overlay (13) has been
    // dismissed (0), deliver "Game" so the shipped in-game HUD renders over the REAL
    // 3D city. This does NOT fake the load: deserialization/SaveLoaded really ran.
    static bool sSawLoading = false, sLoaded = false;
    static const bool sNoOverrides = getenv("CS2_NO_OVERRIDES") != nullptr;
    if (sNoOverrides) {
        // real values only (scaffolding removal test)
    } else {
    if (b->eventName == "overlay.activeScreen.update") {
        if (b->json == "[13]") sSawLoading = true;
        else if (sSawLoading && b->json == "[0]" && !sLoaded) {
            sLoaded = true;
            // Actively switch the shipped HTML UI into the in-game HUD once the REAL
            // load has dismissed the loading overlay. The deserialization really ran.
            View *v = gViews.empty() ? nullptr : gViews.front();
            EmitEventToPage(v, "app.activeUI.update", "[\"Game\"]");
            fprintf(stderr, "[cs2-shim] ORCH: load dismissed -> forcing app.activeUI=Game\n");
            if (getenv("CS2_HIDE_AFTER_LOAD")) cs2_hide_webview();
        }
    }
    if (sLoaded && b->eventName == "app.activeUI.update") b->json = "[\"Game\"]";
    if (b->eventName == "app.activeUIModsLocation.update") b->json = "[false]";
    else if (b->eventName == "app.canContinueGame.update") b->json = "[false]";
    else if (b->eventName == "app.ownedPrerequisites.update") b->json = "[[]]";
    else if (b->eventName == "app.checkContinueGamePrerequisites.update") b->json = "[[]]";
    else if (b->eventName == "paradox.activeDialogs.update") b->json = "[[]]";
    else if (b->eventName == "whatsnew.panel.update") b->json = "[null]";
    else if (b->eventName == "options.interfaceScaling.update") b->json = "[1]";
    else if (b->eventName == "options.textScale.update") b->json = "[1]";
    else if (b->eventName == "options.toolbarScale.update") b->json = "[1]";
    else if (b->eventName == "paradox.requestActive.update") b->json = "[null]";
    else if (b->eventName == "inputRebinding.activeRebinding.update") b->json = "[null]";
    else if (b->eventName == "inputRebinding.activeConflict.update") b->json = "[null]";
    }

    View *target = gViews.empty() ? nullptr : gViews.front();
    fprintf(stderr, "[cs2-shim] EndEvent %s payload=%s\n", b->eventName.c_str(), b->json.c_str());
    fflush(stderr);
    EmitEventToPage(target, b->eventName, b->json);
    b->json.clear();
}

// Result of a page-initiated call (engine.call): the managed handler runs ResultBegin, writes its value with the Bind*
// functions, then ResultEnd (or ResultVoid when it returns nothing). cs2_cohtml_call() has opened "[" before the handler
// and reads the json afterwards, so these only report that a result is wanted.
int32_t CSharp_ResultBegin(void *binderPtr) { return as<Binder>(binderPtr, kBinder) != nullptr ? 1 : 0; }
void CSharp_ResultEnd(void *binderPtr) { (void)binderPtr; }
void CSharp_ResultVoid(void *binderPtr) { (void)binderPtr; }

void CSharp_BindUndefined(void *binderPtr) {
    if (auto *b = as<Binder>(binderPtr, kBinder)) BinderPush(b, "null");
}
void CSharp_BindNull(void *binderPtr) {
    if (auto *b = as<Binder>(binderPtr, kBinder)) BinderPush(b, "null");
}
void CSharp_Bind__SWIG_0(void *p, int32_t v) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, v ? "true" : "false");
}
void CSharp_Bind__SWIG_1(void *p, int8_t v) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, std::to_string(static_cast<int>(v)));
}
void CSharp_Bind__SWIG_2(void *p, uint8_t v) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, std::to_string(static_cast<int>(v)));
}
void CSharp_Bind__SWIG_3(void *p, int32_t v) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, std::to_string(v));
}
void CSharp_Bind__SWIG_4(void *p, uint32_t v) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, std::to_string(v));
}
void CSharp_Bind__SWIG_5(void *p, int64_t v) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, std::to_string(v));
}
void CSharp_Bind__SWIG_6(void *p, uint64_t v) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, std::to_string(v));
}
void CSharp_Bind__SWIG_7(void *p, float v) {
    if (auto *b = as<Binder>(p, kBinder)) {
        char buf[64];
        snprintf(buf, sizeof(buf), "%.9g", static_cast<double>(v));
        BinderPush(b, buf);
    }
}
void CSharp_Bind__SWIG_8(void *p, double v) {
    if (auto *b = as<Binder>(p, kBinder)) {
        char buf[64];
        snprintf(buf, sizeof(buf), "%.17g", v);
        BinderPush(b, buf);
    }
}
void CSharp_Bind__SWIG_9(void *p, const char *v) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, JsonEscape(v));
}

void CSharp_ArrayBegin(void *p, uint64_t count) {
    (void)count;
    if (auto *b = as<Binder>(p, kBinder)) BinderOpen(b, 'a');
}
void CSharp_ArrayEnd(void *p) {
    if (auto *b = as<Binder>(p, kBinder)) BinderClose(b);
}
void CSharp_MapBegin(void *p, uint64_t count) {
    (void)count;
    if (auto *b = as<Binder>(p, kBinder)) BinderOpen(b, 'o');
}
void CSharp_MapEnd(void *p) {
    if (auto *b = as<Binder>(p, kBinder)) BinderClose(b);
}
void CSharp_TypeBegin(void *p, const char *name) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return;
    BinderOpen(b, 'o');
    // CoHTML typed objects use a valid discriminator property. The previous
    // implementation wrote a bare string key, producing invalid JSON such as
    // {"TypeName","field":...} and aborting React rendering.
    if (!b->stack.empty()) {
        const size_t top = b->stack.size() - 1;
        BinderSeparator(b);
        b->json += "\"__Type\":";
        b->json += JsonEscape(name);
        b->first[top] = false;
        b->expectKey[top] = true;
    }
}
void CSharp_PropertyName(void *p, const char *name) {
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, JsonEscape(name));
}
void CSharp_TypeEnd(void *p) {
    if (auto *b = as<Binder>(p, kBinder)) BinderClose(b);
}

int32_t CSharp_BindObject(void *p, void *object, void *typeInfo) {
    (void)object;
    (void)typeInfo;
    if (auto *b = as<Binder>(p, kBinder)) BinderPush(b, "{}");
    return 1;
}

}  // namespace

// ---------------------------------------------------------------------------
// Page -> managed dispatch
// ---------------------------------------------------------------------------
extern "C" int cs2_cohtml_dispatch_event(const char *name, const char *argsJson) {
    (void)argsJson;
    if (name == nullptr) return 0;
    fprintf(stderr, "[cs2-shim] page event: %s args=%s\n", name, argsJson ? argsJson : "[]");
    fflush(stderr);
    int invoked = 0;
    // DispatchToView runs managed code that can create or destroy views
    // (erasing from gViews), so never hold iterators across the call.
    std::vector<View *> views(gViews);
    for (View *view : views) {
        invoked += DispatchToView(view, name, argsJson ? argsJson : "[]");
    }
    const bool queueableMenuAction = strncmp(name, "menu.", 5) == 0;
    if (invoked == 0 && (strstr(name, ".subscribe") != nullptr || queueableMenuAction)) {
        gPendingPageEvents.push_back({name, argsJson ? argsJson : "[]"});
        fprintf(stderr, "[cs2-shim] queued early page event: %s\n", name);
        fflush(stderr);
    } else if (invoked == 0) {
        fprintf(stderr, "[cs2-shim] unhandled page event: %s\n", name);
    } else {
        fprintf(stderr, "[cs2-shim] dispatched page event: %s callbacks=%d\n", name, invoked);
    }
    return invoked;
}

// engine.call(name, ...args) from the page: run the managed BindCall handler and hand its return value back as
// cohtml does (the page's engine listens for "_Result" [requestId, value] / "_Reject" [requestId, reason]).
// The handler writes its result through the binder (CSharp_Bind*) after any events it raised (those reset the binder).
extern "C" void cs2_cohtml_call(const char *name, const char *argsJson, int requestId) {
    if (name == nullptr) return;
    std::vector<View *> views(gViews);
    for (View *view : views) {
        Binder *b = view->binder;
        std::vector<EventSlot> slots;
        auto range = view->calls.equal_range(name);
        for (auto it = range.first; it != range.second; ++it) slots.push_back(it->second);
        if (slots.empty() || slots[0].callback == nullptr) continue;
        std::shared_ptr<JVal> args;
        JsonParser parser(argsJson && *argsJson ? argsJson : "[]");
        args = parser.Parse();
        if (!args) args = std::make_shared<JVal>();
        if (args->type != JVal::Array) { auto wrap = std::make_shared<JVal>(); wrap->type = JVal::Array; wrap->arr.push_back(args); args = wrap; }
        std::string result = "null";
        if (b != nullptr) {
            b->json.clear(); b->stack.clear(); b->first.clear(); b->expectKey.clear(); b->inEvent = false;
            b->json.push_back('['); b->stack.push_back('a'); b->first.push_back(true); b->expectKey.push_back(false);
            ReaderFrame frame; frame.container = args; b->readerFrames.push_back(frame);
        }
        slots[0].callback(b, slots[0].id, 0);
        if (b != nullptr) {
            b->readerFrames.pop_back();
            while (!b->stack.empty()) BinderClose(b);
            // b->json is "[value]" (or "[]" when the handler returned nothing)
            std::string j = b->json;
            if (j.size() > 2 && j.front() == '[' && j.back() == ']') result = j.substr(1, j.size() - 2);
            b->json.clear();
        }
        fprintf(stderr, "[cs2-shim] call %s #%d -> %.200s\n", name, requestId, result.c_str());
        fflush(stderr);
        EmitEventToPage(view, "_Result", "[" + std::to_string(requestId) + "," + result + "]");
        return;
    }
    fprintf(stderr, "[cs2-shim] call %s #%d: no handler\n", name, requestId);
    fflush(stderr);
    View *v = gViews.empty() ? nullptr : gViews.front();
    EmitEventToPage(v, "_Reject", "[" + std::to_string(requestId) + "," + JsString(std::string("no handler for ") + name) + "]");
}

// Synchronous page -> managed call. Returns a malloc'd JSON object
// {"n":<handlers invoked>,"u":[[eventName,argsArray],...]} with every event the
// handlers emitted to the page during the call. Caller frees.
extern "C" char *cs2_cohtml_dispatch_sync(const char *name, const char *argsJson) {
    if (name == nullptr) return strdup("{\"n\":0,\"u\":[]}");
    std::vector<std::pair<std::string, std::string>> captured;
    auto *saved = gCapture;
    gCapture = &captured;
    int invoked = 0;
    std::vector<View *> views(gViews);
    for (View *view : views) invoked += DispatchToView(view, name, argsJson ? argsJson : "[]");
    gCapture = saved;
    // invoked == 0: the page falls back to its normal event path, which queues it.
    std::string out = "{\"n\":" + std::to_string(invoked) + ",\"u\":[";
    for (size_t i = 0; i < captured.size(); ++i) {
        if (i) out += ",";
        out += "[" + JsString(captured[i].first) + "," + captured[i].second + "]";
    }
    out += "]}";
    return strdup(out.c_str());
}

// Called synchronously from the page at document start, before any page
// script runs: cohtml raises OnReadyForBindings at that point, so C# has
// registered every binding before the page's first engine.trigger.
extern "C" char *cs2_cohtml_ready_sync(void) {
    std::vector<std::pair<std::string, std::string>> captured;
    auto *saved = gCapture;
    gCapture = &captured;
    int delivered = 0;
    std::vector<View *> views(gViews);
    for (View *view : views) {
        Listener *l = view->listener;
        if (view->ready || l == nullptr || l->delegates[6] == nullptr) continue;
        fprintf(stderr, "[cs2-shim] OnReadyForBindings at document start\n");
        fflush(stderr);
        reinterpret_cast<DirectorFn>(l->delegates[6])(l);
        view->ready = true;
        ++delivered;
    }
    gCapture = saved;
    std::string out = "{\"n\":" + std::to_string(delivered) + ",\"u\":[";
    for (size_t i = 0; i < captured.size(); ++i) {
        if (i) out += ",";
        out += "[" + JsString(captured[i].first) + "," + captured[i].second + "]";
    }
    out += "]}";
    return strdup(out.c_str());
}

extern "C" int cs2_cohtml_has_view(void) { return gViews.empty() ? 0 : 1; }

// Called by the host once the document has loaded and the engine object exists.
extern "C" void cs2_cohtml_on_page_ready(void) {
    fprintf(stderr, "[cs2-shim] page ready; delivering director callbacks\n");
    std::vector<View *> views(gViews);
    for (View *view : views) {
        if (view->listener == nullptr) {
            continue;
        }
        Listener *l = view->listener;
        // OnFinishLoad(url, swigId) -- delegate 5
        if (l->delegates[5] != nullptr) {
            auto fn = reinterpret_cast<void (*)(const char *, void *)>(l->delegates[5]);
            fn(view->loadedUrl.c_str(), l);
        }
        // OnDOMBuilt(swigId) -- delegate 3
        if (l->delegates[3] != nullptr) {
            reinterpret_cast<DirectorFn>(l->delegates[3])(l);
        }
        // OnReadyForBindings(swigId) -- delegate 6 (normally already delivered
        // at document start by cs2_cohtml_ready_sync)
        if (!view->ready && l->delegates[6] != nullptr) {
            fprintf(stderr, "[cs2-shim] calling OnReadyForBindings (late)\n");
            fflush(stderr);
            reinterpret_cast<DirectorFn>(l->delegates[6])(l);
        }
        fprintf(stderr, "[cs2-shim] OnReadyForBindings returned\n");
        fflush(stderr);
        view->ready = true;
    }
    // Tell the bundle that bindings are live; this resolves engine.whenReady.
    Eval("window.engine&&window.engine._bindingsReady&&window.engine._bindingsReady();");
}

// ---------------------------------------------------------------------------
// Argument readers (page -> managed trigger/call callbacks)
// ---------------------------------------------------------------------------
// cohtml.Net's JsonReader pulls event arguments through the
// cohtmlNative.Read* P/Invokes. The value under the cursor comes from the
// topmost ReaderFrame pushed by DispatchToView; each scalar read advances.

extern "C" {

namespace {

JVal *ReaderCurrent(Binder *b) {
    if (b->readerFrames.empty()) return nullptr;
    ReaderFrame &f = b->readerFrames.back();
    if (f.selected != nullptr) return f.selected;
    if (f.container == nullptr) return nullptr;
    if (f.container->type == JVal::Array) {
        if (f.index >= f.container->arr.size()) return nullptr;
        return f.container->arr[f.index].get();
    }
    if (f.container->type == JVal::Object) {
        if (f.atKey) {
            if (f.index >= f.container->obj.size()) return nullptr;
            b->scratch.type = JVal::Str;
            b->scratch.str = f.container->obj[f.index].first;
            return &b->scratch;
        }
        if (f.index >= f.container->obj.size()) return nullptr;
        return f.container->obj[f.index].second.get();
    }
    return f.container.get();
}

void ReaderAdvance(Binder *b) {
    if (b->readerFrames.empty()) return;
    ReaderFrame &f = b->readerFrames.back();
    if (f.selected != nullptr) {
        f.selected = nullptr;
        return;
    }
    if (f.container == nullptr) return;
    if (f.container->type == JVal::Array) {
        ++f.index;
    } else if (f.container->type == JVal::Object) {
        if (!f.atKey) {
            ++f.index;
            f.atKey = true;
        } else {
            f.atKey = false;
        }
    }
}

double ReaderNumber(JVal *v, double fallback) { return (v != nullptr && v->type == JVal::Number) ? v->num : fallback; }

}  // namespace

int32_t CSharp_ReadBool(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    if (v == nullptr) return 0;
    if (v->type == JVal::Bool) return v->boolVal ? 1 : 0;
    if (v->type == JVal::Number) return v->num != 0.0 ? 1 : 0;
    return 0;
}

uint8_t CSharp_ReadByte(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    return static_cast<uint8_t>(ReaderNumber(v, 0));
}

int8_t CSharp_ReadSignedByte(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    return static_cast<int8_t>(ReaderNumber(v, 0));
}

uint32_t CSharp_ReadUnsigned(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    return static_cast<uint32_t>(ReaderNumber(v, 0));
}

int32_t CSharp_ReadInt(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    return static_cast<int32_t>(ReaderNumber(v, 0));
}

uint64_t CSharp_ReadUnsignedLong(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    return static_cast<uint64_t>(ReaderNumber(v, 0));
}

int64_t CSharp_ReadLong(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    return static_cast<int64_t>(ReaderNumber(v, 0));
}

float CSharp_ReadFloat(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    return static_cast<float>(ReaderNumber(v, 0));
}

double CSharp_ReadDouble(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    return ReaderNumber(v, 0);
}

const char *CSharp_ReadString(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return nullptr;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    // Mono frees the returned pointer after marshaling; hand it a copy.
    if (v == nullptr) return strdup("");
    if (v->type == JVal::Str) return strdup(v->str.c_str());
    if (v->type == JVal::Number) {
        char buf[64];
        if (v->isInt) snprintf(buf, sizeof(buf), "%lld", static_cast<long long>(v->intVal));
        else snprintf(buf, sizeof(buf), "%.9g", v->num);
        return strdup(buf);
    }
    if (v->type == JVal::Bool) return strdup(v->boolVal ? "true" : "false");
    return strdup("");
}

uint64_t CSharp_ReadArrayBegin(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    ReaderFrame frame;
    if (v != nullptr && v->type == JVal::Array) {
        frame.container = std::make_shared<JVal>(*v);
        b->readerFrames.push_back(frame);
        return v->arr.size();
    }
    frame.container = std::make_shared<JVal>();
    b->readerFrames.push_back(frame);
    return 0;
}

void CSharp_ReadArrayElement(void *p, uint64_t index) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return;
    if (b->readerFrames.empty()) return;
    b->readerFrames.back().index = static_cast<size_t>(index);
    b->readerFrames.back().atKey = true;
}

void CSharp_ReadArrayEnd(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return;
    if (b->readerFrames.size() > 1) b->readerFrames.pop_back();
}

uint64_t CSharp_ReadMapBegin(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    ReaderAdvance(b);
    ReaderFrame frame;
    if (v != nullptr && v->type == JVal::Object) {
        frame.container = std::make_shared<JVal>(*v);
        b->readerFrames.push_back(frame);
        return v->obj.size();
    }
    frame.container = std::make_shared<JVal>();
    b->readerFrames.push_back(frame);
    return 0;
}

void CSharp_ReadMapKeyValue(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return;
    if (b->readerFrames.empty()) return;
    b->readerFrames.back().atKey = true;
}

void CSharp_ReadMapEnd(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return;
    if (b->readerFrames.size() > 1) b->readerFrames.pop_back();
}

int32_t CSharp_ReadProperty(void *p, const char *name) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr || name == nullptr) return 0;
    if (b->readerFrames.empty()) return 0;
    ReaderFrame &f = b->readerFrames.back();
    if (f.container == nullptr || f.container->type != JVal::Object) return 0;
    for (const auto &kv : f.container->obj) {
        if (kv.first == name) {
            f.selected = kv.second.get();
            return 1;
        }
    }
    return 0;
}

int32_t CSharp_ReadType(void *p, const char *name) {
    return CSharp_ReadProperty(p, name);
}

int32_t CSharp_PeekValueType(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr) return 0;
    JVal *v = ReaderCurrent(b);
    if (v == nullptr) return 0;  // Null
    switch (v->type) {
        case JVal::Null: return 0;      // Null
        case JVal::Bool: return 2;      // Boolean
        case JVal::Number: return 3;    // Number
        case JVal::Str: return 4;       // String
        case JVal::Object: return 5;    // Object
        case JVal::Array: return 6;     // Array
    }
    return 0;
}

void CSharp_SkipValue(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b != nullptr) ReaderAdvance(b);
}

int32_t CSharp_GetArgumentsCount(void *p) {
    auto *b = as<Binder>(p, kBinder);
    if (b == nullptr || b->readerFrames.empty()) return 0;
    const ReaderFrame &f = b->readerFrames.front();
    if (f.container == nullptr || f.container->type != JVal::Array) return 0;
    return static_cast<int32_t>(f.container->arr.size());
}

}  // extern "C"

// ---------------------------------------------------------------------------
// Localization (engine.translate -> ILocalizationManager director)
// ---------------------------------------------------------------------------
// cohtml.Net sets SystemSettings.localizationManager; JS engine.translate(key)
// resolves synchronously through the SWIG director delegate which fills a
// TranslationData via InternalSet. The WebKit host exposes the same contract
// through the blocking cs2loc:// scheme.

namespace {

using TranslateDelegate = void (*)(const char *key, void *data, void *swigId);

struct LocManager {
    TranslateDelegate delegate0 = nullptr;
    int id = 1;
};

LocManager *gLocManager = nullptr;
std::string gTranslationBuffer;
char gTranslationOut[8192];

// Real localized strings, sourced from the shipped Locale.cok/en-US.loc.
// The managed LocalizationManager's dictionary is empty on this port (the
// runtime AssetDatabase index of the .cok tree is not populated), so its
// translate delegate returns the key verbatim. We serve the game's OWN
// localization data through the cohtml replacement's translate() bridge
// instead. This is a bridge-side substitution, not fabricated text.
// See port/notes/036-bridge-side-loc-dictionary.md.
// WS-B: C-only locale table. The shipped version used std::unordered_map /
// std::ifstream here, whose allocations go through Unity's process-global
// operator new. cs2_cohtml_translate() is called from WebKit's sync-IPC
// scheme-handler thread (CS2LocSchemeHandler), so loading a 22k-entry STL
// map on that thread with Unity's allocator is a prime heap-corruption
// suspect for the no-interposer SIGSEGV. Use malloc + a sorted char* array
// (binary search) and pthread_once instead: no C++ operator new in the
// WebKit-thread call path at all.
struct LocEntry { char *key; char *val; };
static LocEntry *gLocEntries = nullptr;
static size_t gLocCount = 0;
static pthread_once_t gLocDictOnce = PTHREAD_ONCE_INIT;

static int LocCmp(const void *a, const void *b) {
    const LocEntry *ea = static_cast<const LocEntry *>(a);
    const LocEntry *eb = static_cast<const LocEntry *>(b);
    return strcmp(ea->key, eb->key);
}

static void LoadLocDict() {
    Dl_info info;
    void *addr = reinterpret_cast<void *>(&LoadLocDict);
    if (dladdr(addr, &info) == 0 || info.dli_fname == nullptr) {
        fprintf(stderr, "[cs2-shim] dladdr failed for locale dict lookup\n");
        return;
    }
    const char *dylib = info.dli_fname;
    const char *slash = strrchr(dylib, '/');
    char path[4096];
    if (slash == nullptr) {
        snprintf(path, sizeof(path), "en-US.loc.dict");
    } else {
        snprintf(path, sizeof(path), "%.*s/en-US.loc.dict",
                 (int)(slash - dylib), dylib);
    }
    FILE *f = fopen(path, "rb");
    if (!f) {
        fprintf(stderr, "[cs2-shim] locale dict not found: %s\n", path);
        return;
    }
    char magic[8] = {0};
    if (fread(magic, 1, 8, f) != 8 || memcmp(magic, "CS2DICT1", 8) != 0) {
        fprintf(stderr, "[cs2-shim] bad locale dict magic: %s\n", path);
        fclose(f);
        return;
    }
    uint32_t n = 0;
    if (fread(&n, 4, 1, f) != 1 || n > 2000000u) {
        fclose(f);
        return;
    }
    LocEntry *entries = static_cast<LocEntry *>(calloc(n, sizeof(LocEntry)));
    if (entries == nullptr) { fclose(f); return; }
    uint32_t count = 0;
    for (uint32_t i = 0; i < n; ++i) {
        uint32_t kl = 0, vl = 0;
        if (fread(&kl, 4, 1, f) != 1 || kl > (1u << 20)) break;
        char *k = static_cast<char *>(malloc(static_cast<size_t>(kl) + 1));
        if (k == nullptr || fread(k, 1, kl, f) != kl) { free(k); break; }
        k[kl] = '\0';
        if (fread(&vl, 4, 1, f) != 1 || vl > (1u << 20)) { free(k); break; }
        char *v = static_cast<char *>(malloc(static_cast<size_t>(vl) + 1));
        if (v == nullptr || fread(v, 1, vl, f) != vl) { free(k); free(v); break; }
        v[vl] = '\0';
        entries[count].key = k;
        entries[count].val = v;
        ++count;
    }
    fclose(f);
    qsort(entries, count, sizeof(LocEntry), LocCmp);
    gLocEntries = entries;
    gLocCount = count;
    fprintf(stderr, "[cs2-shim] loaded %zu locale entries from %s (C allocator)\n",
            gLocCount, path);
    fflush(stderr);
}

}  // namespace

extern "C" {

void *CSharp_new_ILocalizationManager(void) {
    fprintf(stderr, "[cs2-shim] new_ILocalizationManager\n");
    fflush(stderr);
    if (gLocManager == nullptr) gLocManager = new LocManager();
    return gLocManager;
}

void CSharp_delete_ILocalizationManager(void *p) { (void)p; }

void CSharp_ILocalizationManager_director_connect(void *p, void *delegate0) {
    auto *m = static_cast<LocManager *>(p);
    if (m == nullptr) return;
    m->delegate0 = reinterpret_cast<TranslateDelegate>(delegate0);
    fprintf(stderr, "[cs2-shim] localization director connected: %p\n", delegate0);
    fflush(stderr);
}

void CSharp_SystemSettings_LocalizationManagerInstance_set(void *settings, void *manager) {
    (void)settings;
    (void)manager;
}

void *CSharp_SystemSettings_LocalizationManagerInstance_get(void *settings) {
    (void)settings;
    return nullptr;
}

void CSharp_ILocalizationManager_TranslationData_InternalSet(void *data, const char *text, uint32_t lengthBytes) {
    (void)data;
    gTranslationBuffer.assign(text ? text : "", lengthBytes);
}

void CSharp_delete_ILocalizationManager_TranslationData(void *data) { (void)data; }

void CSharp_ILocalizationManager_Translate(void *p, const char *key, void *data) {
    // Base-class fallthrough; the director path is driven by cs2_cohtml_translate.
    (void)p; (void)key; (void)data;
}

void CSharp_ILocalizationManager_TranslateSwigExplicitILocalizationManager(void *p, const char *key, void *data) {
    (void)p; (void)key; (void)data;
}

const char *cs2_cohtml_translate(const char *key) {
    // cohtml semantics: engine.translate(key) asks the game's ILocalizationManager (Colossal LocalizationManager:
    // active locale, fallback locale, mod/user sources). The static en-US.loc.dict is only a fallback while the
    // managed manager is not connected yet; every fallback hit is counted so it can be removed once it stays at 0.
    static unsigned fallbackHits = 0, liveHits = 0;
    gTranslationOut[0] = '\0';
    if (key == nullptr) return gTranslationOut;
    if (gLocManager != nullptr && gLocManager->delegate0 != nullptr) {
        gTranslationBuffer.clear();
        gLocManager->delegate0(key, gLocManager, gLocManager);
        if (!gTranslationBuffer.empty() && gTranslationBuffer != key) {
            snprintf(gTranslationOut, sizeof(gTranslationOut), "%s", gTranslationBuffer.c_str());
            if ((++liveHits & 1023) == 1) { fprintf(stderr, "[cs2-shim] translate live #%u key=%s\n", liveHits, key); fflush(stderr); }
            return gTranslationOut;
        }
    }
    pthread_once(&gLocDictOnce, LoadLocDict);
    if (gLocEntries != nullptr) {
        LocEntry needle;
        needle.key = const_cast<char *>(key);
        needle.val = nullptr;
        const LocEntry *found = static_cast<const LocEntry *>(
            bsearch(&needle, gLocEntries, gLocCount, sizeof(LocEntry), LocCmp));
        if (found != nullptr) {
            snprintf(gTranslationOut, sizeof(gTranslationOut), "%s", found->val);
            ++fallbackHits;
            fprintf(stderr, "[cs2-shim] translate FALLBACK #%u key=%s (manager=%p delegate=%d)\n", fallbackHits, key,
                    static_cast<void *>(gLocManager), gLocManager && gLocManager->delegate0 ? 1 : 0);
            fflush(stderr);
            return gTranslationOut;
        }
    }
    snprintf(gTranslationOut, sizeof(gTranslationOut), "%s", key);
    return gTranslationOut;
}


// Input event data. UIInputSystem fills MouseEventData / KeyEventData objects
// and passes them to View.MouseEvent / View.KeyEvent; the shim forwards them to
// the page's input dispatcher (kInputDispatch in macos_host.mm).
struct Cs2EventModifiers { int32_t f[7]; };
struct Cs2MouseModifiers { int32_t f[5]; };
struct Cs2MouseEvent {
    int32_t type = 0, button = 0, x = 0, y = 0, dx = 0, dy = 0;
    float wheelX = 0, wheelY = 0;
    Cs2EventModifiers mods = {};
    Cs2MouseModifiers mouse = {};
};
struct Cs2KeyEvent {
    int32_t keyCode = 0, type = 0, location = 0, autoRepeat = 0, numPad = 0, systemKey = 0;
    Cs2EventModifiers mods = {};
};
void* CSharp_new_EventModifiersState(void) { return new Cs2EventModifiers(); }
void CSharp_delete_EventModifiersState(void* p) { (void)p; /* may point into an event; events own their state */ }
void* CSharp_new_EventMouseModifiersState(void) { return new Cs2MouseModifiers(); }
void CSharp_delete_EventMouseModifiersState(void* p) { (void)p; }
void CSharp_EventMouseModifiersState_IsLeftButtonDown_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseModifiers *>(p)->f[0] = v; }
int32_t CSharp_EventMouseModifiersState_IsLeftButtonDown_get(void* p) { return p ? static_cast<Cs2MouseModifiers *>(p)->f[0] : 0; }
void CSharp_EventMouseModifiersState_IsMiddleButtonDown_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseModifiers *>(p)->f[1] = v; }
int32_t CSharp_EventMouseModifiersState_IsMiddleButtonDown_get(void* p) { return p ? static_cast<Cs2MouseModifiers *>(p)->f[1] : 0; }
void CSharp_EventMouseModifiersState_IsRightButtonDown_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseModifiers *>(p)->f[2] = v; }
int32_t CSharp_EventMouseModifiersState_IsRightButtonDown_get(void* p) { return p ? static_cast<Cs2MouseModifiers *>(p)->f[2] : 0; }
void CSharp_EventMouseModifiersState_IsBackButtonDown_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseModifiers *>(p)->f[3] = v; }
int32_t CSharp_EventMouseModifiersState_IsBackButtonDown_get(void* p) { return p ? static_cast<Cs2MouseModifiers *>(p)->f[3] : 0; }
void CSharp_EventMouseModifiersState_IsForwardButtonDown_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseModifiers *>(p)->f[4] = v; }
int32_t CSharp_EventMouseModifiersState_IsForwardButtonDown_get(void* p) { return p ? static_cast<Cs2MouseModifiers *>(p)->f[4] : 0; }

void* CSharp_new_MouseEventData(void) { return new Cs2MouseEvent(); }
void CSharp_delete_MouseEventData(void* p) { delete static_cast<Cs2MouseEvent *>(p); }
void CSharp_MouseEventData_Type_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseEvent *>(p)->type = v; }
int32_t CSharp_MouseEventData_Type_get(void* p) { return p ? static_cast<Cs2MouseEvent *>(p)->type : (int32_t)0; }
void CSharp_MouseEventData_Button_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseEvent *>(p)->button = v; }
int32_t CSharp_MouseEventData_Button_get(void* p) { return p ? static_cast<Cs2MouseEvent *>(p)->button : (int32_t)0; }
void CSharp_MouseEventData_X_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseEvent *>(p)->x = v; }
int32_t CSharp_MouseEventData_X_get(void* p) { return p ? static_cast<Cs2MouseEvent *>(p)->x : (int32_t)0; }
void CSharp_MouseEventData_Y_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseEvent *>(p)->y = v; }
int32_t CSharp_MouseEventData_Y_get(void* p) { return p ? static_cast<Cs2MouseEvent *>(p)->y : (int32_t)0; }
void CSharp_MouseEventData_WheelX_set(void* p, float v) { if (p) static_cast<Cs2MouseEvent *>(p)->wheelX = v; }
float CSharp_MouseEventData_WheelX_get(void* p) { return p ? static_cast<Cs2MouseEvent *>(p)->wheelX : (float)0; }
void CSharp_MouseEventData_WheelY_set(void* p, float v) { if (p) static_cast<Cs2MouseEvent *>(p)->wheelY = v; }
float CSharp_MouseEventData_WheelY_get(void* p) { return p ? static_cast<Cs2MouseEvent *>(p)->wheelY : (float)0; }
void CSharp_MouseEventData_DeltaX_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseEvent *>(p)->dx = v; }
int32_t CSharp_MouseEventData_DeltaX_get(void* p) { return p ? static_cast<Cs2MouseEvent *>(p)->dx : (int32_t)0; }
void CSharp_MouseEventData_DeltaY_set(void* p, int32_t v) { if (p) static_cast<Cs2MouseEvent *>(p)->dy = v; }
int32_t CSharp_MouseEventData_DeltaY_get(void* p) { return p ? static_cast<Cs2MouseEvent *>(p)->dy : (int32_t)0; }
void* CSharp_MouseEventData_Modifiers_get(void* p) { return p ? &static_cast<Cs2MouseEvent *>(p)->mods : nullptr; }
void CSharp_MouseEventData_Modifiers_set(void* p, void* m) {
    auto *e = static_cast<Cs2MouseEvent *>(p);
    if (e && m && m != &e->mods) e->mods = *static_cast<Cs2EventModifiers *>(m);
}
void* CSharp_MouseEventData_MouseModifiers_get(void* p) { return p ? &static_cast<Cs2MouseEvent *>(p)->mouse : nullptr; }
void CSharp_MouseEventData_MouseModifiers_set(void* p, void* m) {
    auto *e = static_cast<Cs2MouseEvent *>(p);
    if (e && m && m != &e->mouse) e->mouse = *static_cast<Cs2MouseModifiers *>(m);
}

void* CSharp_new_KeyEventData(void) { return new Cs2KeyEvent(); }
void CSharp_delete_KeyEventData(void* p) { delete static_cast<Cs2KeyEvent *>(p); }
void CSharp_KeyEventData_KeyCode_set(void* p, int32_t v) { if (p) static_cast<Cs2KeyEvent *>(p)->keyCode = v; }
int32_t CSharp_KeyEventData_KeyCode_get(void* p) { return p ? static_cast<Cs2KeyEvent *>(p)->keyCode : 0; }
void CSharp_KeyEventData_Type_set(void* p, int32_t v) { if (p) static_cast<Cs2KeyEvent *>(p)->type = v; }
int32_t CSharp_KeyEventData_Type_get(void* p) { return p ? static_cast<Cs2KeyEvent *>(p)->type : 0; }
void CSharp_KeyEventData_Location_set(void* p, int32_t v) { if (p) static_cast<Cs2KeyEvent *>(p)->location = v; }
int32_t CSharp_KeyEventData_Location_get(void* p) { return p ? static_cast<Cs2KeyEvent *>(p)->location : 0; }
void CSharp_KeyEventData_IsAutoRepeat_set(void* p, int32_t v) { if (p) static_cast<Cs2KeyEvent *>(p)->autoRepeat = v; }
int32_t CSharp_KeyEventData_IsAutoRepeat_get(void* p) { return p ? static_cast<Cs2KeyEvent *>(p)->autoRepeat : 0; }
void CSharp_KeyEventData_IsNumPad_set(void* p, int32_t v) { if (p) static_cast<Cs2KeyEvent *>(p)->numPad = v; }
int32_t CSharp_KeyEventData_IsNumPad_get(void* p) { return p ? static_cast<Cs2KeyEvent *>(p)->numPad : 0; }
void CSharp_KeyEventData_IsSystemKey_set(void* p, int32_t v) { if (p) static_cast<Cs2KeyEvent *>(p)->systemKey = v; }
int32_t CSharp_KeyEventData_IsSystemKey_get(void* p) { return p ? static_cast<Cs2KeyEvent *>(p)->systemKey : 0; }
void* CSharp_KeyEventData_Modifiers_get(void* p) { return p ? &static_cast<Cs2KeyEvent *>(p)->mods : nullptr; }
void CSharp_KeyEventData_Modifiers_set(void* p, void* m) {
    auto *e = static_cast<Cs2KeyEvent *>(p);
    if (e && m && m != &e->mods) e->mods = *static_cast<Cs2EventModifiers *>(m);
}

void CSharp_View_MouseEvent(void* viewPtr, void* dataPtr) {
    auto *e = static_cast<Cs2MouseEvent *>(dataPtr);
    View *v = viewPtr ? static_cast<View *>(static_cast<Obj *>(viewPtr)) : nullptr;
    if (v == nullptr || v->kind != kView || e == nullptr) return;
    const double u = v->width ? (double)e->x / v->width : 0, w = v->height ? (double)e->y / v->height : 0;
    const int mask = (e->mouse.f[0] ? 1 : 0) | (e->mouse.f[2] ? 2 : 0) | (e->mouse.f[1] ? 4 : 0);
    const int btn = e->button == 2 ? 2 : e->button == 1 ? 1 : e->button;
    char js[256];
    switch (e->type) {
        case 0: snprintf(js, sizeof js, "window.__cs2in&&__cs2in.m(%.5f,%.5f,%d);", u, w, mask); break;
        case 1: snprintf(js, sizeof js, "window.__cs2in&&__cs2in.d(%.5f,%.5f,%d,%d);", u, w, btn, mask); break;
        case 2: snprintf(js, sizeof js, "window.__cs2in&&__cs2in.u(%.5f,%.5f,%d,%d);", u, w, btn, mask); break;
        // wheel units are lines; the game passes positive = towards the user (page down, same input that zooms the
        // camera out), DOM deltaY is pixels with positive = down. (Sign verified dd-arm4: the old negation scrolled up.)
        case 3: snprintf(js, sizeof js, "window.__cs2in&&__cs2in.w(%.5f,%.5f,%.1f,%.1f);", u, w, e->wheelX * 40.0, e->wheelY * 40.0); break;
        default: snprintf(js, sizeof js, "window.__cs2in&&__cs2in.l();"); break;
    }
    cs2_webkit_host_eval(js);
}

void CSharp_View_KeyEvent(void* viewPtr, void* dataPtr) {
    auto *e = static_cast<Cs2KeyEvent *>(dataPtr);
    if (viewPtr == nullptr || e == nullptr) return;
    char js[256];
    if (e->type == 3) snprintf(js, sizeof js, "window.__cs2in&&__cs2in.c(%d);", e->keyCode);
    else if (e->type == 1 || e->type == 2)
        snprintf(js, sizeof js, "window.__cs2in&&__cs2in.k('%s',%d,%d,%d,%d,%d,%d);", e->type == 1 ? "keydown" : "keyup",
                 e->keyCode, e->mods.f[0], e->mods.f[1], e->mods.f[2], e->mods.f[4], e->autoRepeat);
    else return;
    cs2_webkit_host_eval(js);
}

void CSharp_EventModifiersState_IsShiftDown_set(void* p, int32_t v) { if (p) static_cast<Cs2EventModifiers *>(p)->f[0] = v; }
int32_t CSharp_EventModifiersState_IsShiftDown_get(void* p) { return p ? static_cast<Cs2EventModifiers *>(p)->f[0] : 0; }
void CSharp_EventModifiersState_IsCtrlDown_set(void* p, int32_t v) { if (p) static_cast<Cs2EventModifiers *>(p)->f[1] = v; }
int32_t CSharp_EventModifiersState_IsCtrlDown_get(void* p) { return p ? static_cast<Cs2EventModifiers *>(p)->f[1] : 0; }
void CSharp_EventModifiersState_IsAltDown_set(void* p, int32_t v) { if (p) static_cast<Cs2EventModifiers *>(p)->f[2] = v; }
int32_t CSharp_EventModifiersState_IsAltDown_get(void* p) { return p ? static_cast<Cs2EventModifiers *>(p)->f[2] : 0; }
void CSharp_EventModifiersState_IsAltGraphDown_set(void* p, int32_t v) { if (p) static_cast<Cs2EventModifiers *>(p)->f[3] = v; }
int32_t CSharp_EventModifiersState_IsAltGraphDown_get(void* p) { return p ? static_cast<Cs2EventModifiers *>(p)->f[3] : 0; }
void CSharp_EventModifiersState_IsMetaDown_set(void* p, int32_t v) { if (p) static_cast<Cs2EventModifiers *>(p)->f[4] = v; }
int32_t CSharp_EventModifiersState_IsMetaDown_get(void* p) { return p ? static_cast<Cs2EventModifiers *>(p)->f[4] : 0; }
void CSharp_EventModifiersState_IsNumLockOn_set(void* p, int32_t v) { if (p) static_cast<Cs2EventModifiers *>(p)->f[5] = v; }
int32_t CSharp_EventModifiersState_IsNumLockOn_get(void* p) { return p ? static_cast<Cs2EventModifiers *>(p)->f[5] : 0; }
void CSharp_EventModifiersState_IsCapsOn_set(void* p, int32_t v) { if (p) static_cast<Cs2EventModifiers *>(p)->f[6] = v; }
int32_t CSharp_EventModifiersState_IsCapsOn_get(void* p) { return p ? static_cast<Cs2EventModifiers *>(p)->f[6] : 0; }

}  // extern "C"
