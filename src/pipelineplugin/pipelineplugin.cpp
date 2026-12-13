// macOS replacement for Colossal's PipelinePlugin.dll
//
// The Windows build ships a 2.6MB PE exporting 58 symbols. The managed side
// (Colossal.AssetPipeline.Native.NativeCompression) declares the contract as
// [DllImport("PipelinePlugin", EntryPoint=...)]; Unity resolves that to
// libPipelinePlugin.dylib on macOS.
//
// 58 exports decompose as:
//   14  meshopt index/vertex codec   -> meshoptimizer (MIT)
//    4  generic compress/decompress  -> zstd (BSD) / lz4 (BSD-2), selected by
//                                        the managed CompressionFormat enum
//                                        { ZSTD, LZ4 }
//    2  strided filter/unfilter      -> passthrough (see note below)
//    8  math_array_*                 -> meshoptimizer filter API
//   24  model_*                      -> meshoptimizer model API; needs exact
//                                        ImportSettings/MeshDesc struct
//                                        layouts -- NOT yet matched
//    6  tex_*                        -> proprietary texture container +
//                                        block compressor -- NOT yet matched
//
// Anything not implemented returns a failure sentinel rather than plausible-
// looking garbage. See notes/007 for what remains and why.

#include <stdint.h>
#include <stddef.h>
#include <string.h>
#include <stdlib.h>

#include <math.h>
#include "meshoptimizer.h"
#include "zstd.h"
#include "lz4.h"

// Managed enum CompressionFormat { ZSTD = 0, LZ4 = 1 }
#define FMT_ZSTD 0
#define FMT_LZ4  1

#define REA_UNSUPPORTED ((long)-1)

// P/Invoke resolves by exact, unmangled name. Everything below must be extern
// "C", and the dylib must export only these symbols -- the statically linked
// zstd/lz4/meshopt objects would otherwise re-export ~300 internals.
extern "C" {

// ---------------------------------------------------------------- meshopt ---

long compress_meshopt_index_buffer_bound(int index_count, int vertex_count)
{
    return (long)meshopt_encodeIndexBufferBound((size_t)index_count,
                                                (size_t)vertex_count);
}

long compress_meshopt_index_buffer(void* src, int index_count,
                                   void* dst, long dst_size)
{
    size_t n = meshopt_encodeIndexBuffer((unsigned char*)dst, (size_t)dst_size,
                                         (const unsigned int*)src,
                                         (size_t)index_count);
    return (long)n;
}

int decompress_meshopt_index_buffer(void* src, long src_size, int index_count,
                                    int index_size, void* dst)
{
    return meshopt_decodeIndexBuffer(dst, (size_t)index_count,
                                     (size_t)index_size,
                                     (const unsigned char*)src,
                                     (size_t)src_size);
}

long compress_meshopt_vertex_attribute_bound(int vertex_count, int vertex_size)
{
    return (long)meshopt_encodeVertexBufferBound((size_t)vertex_count,
                                                 (size_t)vertex_size);
}

long compress_meshopt_vertex_attribute(void* src, int vertex_count,
                                       int vertex_size, void* dst, long dst_size)
{
    size_t n = meshopt_encodeVertexBuffer((unsigned char*)dst, (size_t)dst_size,
                                          src, (size_t)vertex_count,
                                          (size_t)vertex_size);
    return (long)n;
}

int decompress_meshopt_vertex_attribute(void* src, long src_size,
                                        int vertex_count, int vertex_size,
                                        void* dst)
{
    return meshopt_decodeVertexBuffer(dst, (size_t)vertex_count,
                                      (size_t)vertex_size,
                                      (const unsigned char*)src,
                                      (size_t)src_size);
}

// --------------------------------------------------- generic block codecs ---
// Managed: compress_calc_bound(long srcSize, CompressionFormat)
//          compress_data(IntPtr src, long, IntPtr dst, long, fmt, int level)

long compress_calc_bound(long src_size, int format)
{
    if (format == FMT_ZSTD)
        return (long)ZSTD_compressBound((size_t)src_size);
    if (format == FMT_LZ4)
        return (long)LZ4_compressBound((int)src_size);
    return REA_UNSUPPORTED;
}

long compress_data(void* src, long src_size, void* dst, long dst_size,
                   int format, int level)
{
    if (format == FMT_ZSTD)
        return (long)ZSTD_compress(dst, (size_t)dst_size, src,
                                   (size_t)src_size, level);
    if (format == FMT_LZ4)
        return (long)LZ4_compress_default((char*)dst, (char*)src,
                                          (int)src_size, (int)dst_size);
    return REA_UNSUPPORTED;
}

// Managed: decompress_calc_bound(IntPtr src, long srcSize, CompressionFormat)
// Note the managed side passes the *source*, so the format is known and for
// zstd the framed size is readable; LZ4 has no equivalent cheap probe, and the
// managed caller has no decoded-size argument to pass one.

long decompress_calc_bound(void* src, long src_size, int format)
{
    if (format == FMT_ZSTD)
        return (long)ZSTD_getFrameContentSize((const char*)src, (size_t)src_size);
    return REA_UNSUPPORTED;
}

long decompress_data(void* src, long src_size, void* dst, long dst_size,
                     int format)
{
    if (format == FMT_ZSTD)
        return (long)ZSTD_decompress(dst, (size_t)dst_size, src,
                                     (size_t)src_size);
    if (format == FMT_LZ4)
        return (long)LZ4_decompress_safe((const char*)src, (char*)dst,
                                         (int)src_size, (int)dst_size);
    return REA_UNSUPPORTED;
}

// --------------------------------------------------------- strided filters ---
//
// Lossless byte-plane + delta filter, recovered from shipped map data: the
// stored stream holds byte 0 of every element, then byte 1, and so on, with one
// running delta (mod 256) across the whole stream. Verified on 2-byte terrain
// and 16-byte water blocks (note 178). Trailing bytes that do not fill a whole
// element are appended after the planes; that case is NOT verified.

static void strided(const uint8_t* src, uint8_t* dst, size_t size,
                    size_t stride, int forward)
{
    size_t count = size / stride, k = 0;
    uint8_t acc = 0;
    for (size_t b = 0; b < stride; b++)
        for (size_t i = 0; i < count; i++, k++) {
            if (forward) { uint8_t v = src[i * stride + b]; dst[k] = (uint8_t)(v - acc); acc = v; }
            else         { acc = (uint8_t)(acc + src[k]);   dst[i * stride + b] = acc; }
        }
    for (; k < size; k++) {
        if (forward) { uint8_t v = src[k]; dst[k] = (uint8_t)(v - acc); acc = v; }
        else         { acc = (uint8_t)(acc + src[k]); dst[k] = acc; }
    }
}

static void strided_call(void* src, void* dst, long size, int stride, int forward)
{
    if (!src || !dst || size <= 0 || stride <= 0) return;
    if (src != dst) { strided((const uint8_t*)src, (uint8_t*)dst, (size_t)size, (size_t)stride, forward); return; }
    uint8_t* copy = (uint8_t*)malloc((size_t)size);
    if (!copy) abort();
    memcpy(copy, src, (size_t)size);
    strided(copy, (uint8_t*)dst, (size_t)size, (size_t)stride, forward);
    free(copy);
}

void filter_strided_data(void* src, void* dst, long data_size, int data_stride)
{
    strided_call(src, dst, data_size, data_stride, 1);
}

void unfilter_strided_data(void* src, void* dst, long data_size, int data_stride)
{
    strided_call(src, dst, data_size, data_stride, 0);
}

// ------------------------------------------------- math_array_* conversions ---
//
// meshoptimizer has NO standalone float->half converter: encodeFilterExp is
// the 8/24-bit exponential filter, and its bits==16 path is documented as
// in-place only (destination == data). Calling it with separate buffers
// silently writes nothing, which is exactly what the first round-trip test
// caught. So binary32 <-> binary16 is implemented here directly, IEEE 754
// round-to-nearest-even.
//
// Signatures recovered from Colossal.AssetPipeline.Native:
//   math_array_fp32_to_fp16(IntPtr src, long srcCount, int srcDim,
//                           IntPtr dst, int dstDim)
// srcDim/dstDim are element strides in channels.

static inline uint16_t rea_f32_to_f16(float f)
{
    uint32_t x;
    memcpy(&x, &f, 4);
    uint16_t sign = (uint16_t)((x >> 16) & 0x8000u);
    int      e    = (int)((x >> 23) & 0xFFu);
    uint32_t m    = x & 0x7FFFFFu;

    if (e == 0xFF)                                  // Inf / NaN
        return (uint16_t)(sign | 0x7C00u | (m ? 0x0200u : 0u));

    e = e - 127 + 15;                               // rebase exponent

    if (e >= 0x1F)                                  // overflow -> Inf
        return (uint16_t)(sign | 0x7C00u);

    if (e <= 0) {                                   // subnormal / zero
        if (e < -10) return sign;                   // underflow -> zero
        m |= 0x800000u;                             // implicit leading 1
        int      shift = 14 - e;
        uint32_t h     = m >> shift;
        uint32_t rem   = m & ((1u << shift) - 1u);
        uint32_t half  = 1u << (shift - 1);
        if (rem > half || (rem == half && (h & 1u))) h++;   // nearest-even
        return (uint16_t)(sign | h);
    }

    uint32_t h   = (uint32_t)sign | ((uint32_t)e << 10) | (m >> 13);
    uint32_t rem = m & 0x1FFFu;
    if (rem > 0x1000u || (rem == 0x1000u && (h & 1u))) h++;
    return (uint16_t)h;
}

static inline float rea_f16_to_f32(uint16_t h)
{
    uint32_t sign = (uint32_t)(h & 0x8000u) << 16;
    int      e    = (h >> 10) & 0x1F;
    uint32_t m    = h & 0x3FFu;
    uint32_t out;

    if (e == 0) {
        if (m == 0) {
            out = sign;                             // +/- 0
        } else {                                   // subnormal -> normal
            e = -1;
            do { e++; m <<= 1; } while (!(m & 0x400u));
            m &= 0x3FFu;
            out = sign | ((uint32_t)(127 - 15 - e) << 23) | (m << 13);
        }
    } else if (e == 0x1F) {
        out = sign | 0x7F800000u | (m << 13);       // Inf / NaN
    } else {
        out = sign | ((uint32_t)(e - 15 + 127) << 23) | (m << 13);
    }

    float f;
    memcpy(&f, &out, 4);
    return f;
}

// Layouts and edge behaviour below follow the Windows PipelinePlugin.dll
// (read by disassembly), which is what the game's meshes and shaders expect.

// n = min(srcDim, dstDim) channels are converted; extra dst channels are zeroed.
void math_array_fp32_to_fp16(void* src, long src_count, int src_dim,
                             void* dst, int dst_dim)
{
    if (!src || !dst || src_count <= 0 || src_dim <= 0 || dst_dim <= 0) return;
    const float* s = (const float*)src;
    uint16_t*    d = (uint16_t*)dst;
    int n = src_dim < dst_dim ? src_dim : dst_dim;
    for (long i = 0; i < src_count; i++, s += src_dim, d += dst_dim)
        for (int c = 0; c < dst_dim; c++) d[c] = c < n ? rea_f32_to_f16(s[c]) : 0;
}

void math_array_fp16_to_fp32(void* src, long src_count, int src_dim,
                             void* dst, int dst_dim)
{
    if (!src || !dst || src_count <= 0 || src_dim <= 0 || dst_dim <= 0) return;
    const uint16_t* s = (const uint16_t*)src;
    float*          d = (float*)dst;
    int n = src_dim < dst_dim ? src_dim : dst_dim;
    for (long i = 0; i < src_count; i++, s += src_dim, d += dst_dim)
        for (int c = 0; c < dst_dim; c++) d[c] = c < n ? rea_f16_to_f32(s[c]) : 0.f;
}

void math_array_fp32_drop_mantissa_bits(void* src, long src_count, int drop_bits)
{
    if (!src || src_count <= 0 || drop_bits < 1) return;
    float* p = (float*)src;
    int keep = 23 - (drop_bits < 22 ? drop_bits : 22);
    for (long i = 0; i < src_count; i++) p[i] = meshopt_quantizeFloat(p[i], keep);
}

static inline void oct_encode(const float* n, float* u, float* v)
{
    float l1 = fabsf(n[0]) + fabsf(n[1]) + fabsf(n[2]);
    float inv = l1 == 0.f ? 0.f : 1.f / l1;
    float x = n[0] * inv, y = n[1] * inv;
    if (n[2] >= 0.f) { *u = x; *v = y; }
    else {
        *u = (1.f - fabsf(y)) * (x >= 0.f ? 1.f : -1.f);
        *v = (1.f - fabsf(x)) * (y >= 0.f ? 1.f : -1.f);
    }
}

static inline void oct_decode(float x, float y, float one, float* out)
{
    float z = one - fabsf(x) - fabsf(y);
    float t = z < 0.f ? z : 0.f;
    x += x >= 0.f ? t : -t;
    y += y >= 0.f ? t : -t;
    float inv = 1.f / sqrtf(x * x + y * y + z * z);
    out[0] = x * inv; out[1] = y * inv; out[2] = z * inv;
}

static inline int oct_snorm(float v, float scale)
{
    float c = v < -1.f ? -1.f : v > 1.f ? 1.f : v;
    return (int)(c * scale + (v >= 0.f ? 0.5f : -0.5f));
}

// normals: float3 <-> snorm16 x2 (4 bytes)
void math_array_fp32normals_to_oct16(void* src, long src_count, void* dst)
{
    if (!src || !dst) return;
    const float* s = (const float*)src;
    uint32_t*    d = (uint32_t*)dst;
    for (long i = 0; i < src_count; i++, s += 3) {
        float u, v;
        oct_encode(s, &u, &v);
        d[i] = (uint32_t)(uint16_t)oct_snorm(u, 32767.f)
             | ((uint32_t)(uint16_t)oct_snorm(v, 32767.f) << 16);
    }
}

void math_array_oct16_to_fp32normals(void* src, long src_count, void* dst)
{
    if (!src || !dst) return;
    const int16_t* s = (const int16_t*)src;
    float*         d = (float*)dst;
    for (long i = 0; i < src_count; i++, s += 2, d += 3)
        oct_decode((float)s[0], (float)s[1], 32767.f, d);
}

// tangents: float4 <-> one uint32: bits 0-14 u, 16-30 v, 31 = (w < 0)
void math_array_fp32tangents_to_oct15(void* src, long src_count, void* dst)
{
    if (!src || !dst) return;
    const float* s = (const float*)src;
    uint32_t*    d = (uint32_t*)dst;
    for (long i = 0; i < src_count; i++, s += 4) {
        float u, v;
        oct_encode(s, &u, &v);
        d[i] = ((uint32_t)oct_snorm(u, 16383.f) & 0x7fffu)
             | (((uint32_t)oct_snorm(v, 16383.f) & 0x7fffu) << 16)
             | (s[3] < 0.f ? 0x80000000u : 0u);
    }
}

void math_array_oct15_to_fp32tangents(void* src, long src_count, void* dst)
{
    if (!src || !dst) return;
    const uint32_t* s = (const uint32_t*)src;
    float*          d = (float*)dst;
    for (long i = 0; i < src_count; i++, d += 4) {
        uint32_t p = s[i];
        int x = (int)(p & 0x3fffu) - (int)(p & 0x4000u);
        int y = (int)((p >> 16) & 0x3fffu) - (int)((p >> 16) & 0x4000u);
        if (x < -16383) x = -16383;
        if (y < -16383) y = -16383;
        oct_decode((float)x, (float)y, 16383.f, d);
        d[3] = (p & 0x80000000u) ? -1.f : 1.f;
    }
}
}  // extern "C"
